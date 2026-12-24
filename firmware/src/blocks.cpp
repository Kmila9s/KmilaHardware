// The board's drivers for the FPGA's blocks (HW-E6 E6.5, docs/BLOQUES.md): one kvfpga_block_io whose functions reach
// each block's driver by its index. The edge logic (valid/ready, packets) is the core's (kvfpga_blocks); a driver only
// moves bytes and never waits: the FPGA task calls these inside its edges. Packets cross between the FPGA task and the
// radio through fixed queues; UDP's sockets and BLE's notifications go through one I/O task on core 0, so the FPGA task
// never calls into lwIP or the BLE stack. Each block type is one Kind: a new peripheral adds a kind, nothing else.
// NimBLE-Arduino 2.6.0's NimBLEStream hides Print::availableForWrite (-Woverloaded-virtual): GCC places that warning at
// Print.h, so the pragma covers Arduino.h too. Their headers, not this code.
#pragma GCC diagnostic push
#pragma GCC diagnostic ignored "-Woverloaded-virtual"
#include <Arduino.h>
#include <NimBLEDevice.h>
#pragma GCC diagnostic pop
#include <WiFi.h>
#include <driver/gpio.h>
#include <driver/ledc.h>
#include <driver/uart.h>
#include <esp_heap_caps.h>
#include <esp_now.h>
#include <esp_rom_gpio.h>
#include <freertos/FreeRTOS.h>
#include <freertos/queue.h>
#include <freertos/semphr.h>
#include <freertos/task.h>
#include <hal/uart_periph.h>
#include <lwip/sockets.h>
#include <string.h>

#include "bridge.h"
#include "kmila_fpga.h"
#include "kmila_wifi_cfg.h"

namespace bridge {

namespace {

constexpr size_t kMaxBlocks = 8;
constexpr ledc_mode_t kLedcMode = LEDC_HIGH_SPEED_MODE;
constexpr int kLedcTimers = 4, kLedcChannels = 8;
constexpr int kUartRxBuffer = 1024, kUartEvents = 16;
const uart_port_t kUarts[] = {UART_NUM_1, UART_NUM_2};  // UART0 is Kmila's (D-HW34)
constexpr UBaseType_t kPacketDepth = 4;                  // packets queued each way, per block
constexpr size_t kMaxPacket = KVFPGA_BLOCK_MAX_PACKET;   // any block type's longest packet (kvfpga_blocks.h)
constexpr uint32_t kIoStack = 4096;
constexpr UBaseType_t kIoPriority = 2;
constexpr BaseType_t kIoCore = 0;  // the radio's core; the FPGA runs on core 1
constexpr uint32_t kEspNowSendEndMs = 1000;  // the longest a stop waits for the send in flight (it takes a few ms)
constexpr int64_t kMdnsPort = 5353;  // Kmila's link port is kmila::kTcpPort (kmila_wifi_cfg.h)
// The Nordic UART Service, which BLE terminals (nRF Connect, bleak scripts) know: the central writes RX, the board
// notifies TX.
const char* const kNusService = "6E400001-B5A3-F393-E0A9-E50E24DCCA9E";
const char* const kNusRx = "6E400002-B5A3-F393-E0A9-E50E24DCCA9E";
const char* const kNusTx = "6E400003-B5A3-F393-E0A9-E50E24DCCA9E";

enum Kind : uint8_t { kNone, kPwm, kUart, kUdp, kEspNow, kBle };

struct Packet {
  uint16_t length;
  uint8_t src[6];  // ESP-NOW: the sender's MAC; UDP: its IPv4 address and port
  uint8_t data[kMaxPacket];
};

struct Driver {
  Kind kind = kNone;
  // PWM
  ledc_channel_t channel = LEDC_CHANNEL_0;
  ledc_timer_t timer = LEDC_TIMER_0;
  // UART
  uart_port_t uart = UART_NUM_1;
  QueueHandle_t events = nullptr;
  // UDP, ESP-NOW and BLE: what arrived, and (UDP, BLE) what the I/O task sends
  QueueHandle_t rx = nullptr, tx = nullptr;
  volatile bool overrun = false;
  // UDP
  int socket = -1;
  uint16_t remote_port = 0;  // 0: the last sender's port
  volatile uint32_t peer_ip = 0;
  volatile uint16_t peer_port = 0;
  // ESP-NOW: one packet in flight; the radio's callback ends it
  volatile bool in_flight = false, done = false, ok = false;
  uint32_t refused = 0;           // sends the radio did not take (esp_now_send failed), said at the stop
  esp_err_t last_refusal = ESP_OK;
};

Driver drivers[kMaxBlocks];
size_t driver_count = 0;
int ledc_timers_used = 0, ledc_channels_used = 0, uarts_used = 0;
Packet fpga_scratch;  // the FPGA task's packet in transit (only it uses it)
Packet io_scratch;    // the I/O task's

// The I/O task (UDP and BLE), and ESP-NOW's and BLE's single instances.
TaskHandle_t io_task = nullptr;
volatile bool io_run = false;
SemaphoreHandle_t io_done = nullptr;
Driver* espnow = nullptr;
Driver* ble = nullptr;
volatile bool ble_connected = false;
NimBLECharacteristic* ble_tx = nullptr;

// ---- Parameters ----

bool named(const char* text, uint32_t len, const char* name) { return len == strlen(name) && memcmp(text, name, len) == 0; }

// A block's parameter `name` into `p`; false when it has none.
bool find_param(const kvfpga* f, const kvfpga_block_info& b, const char* name, kvfpga_param_info& p) {
  for (uint32_t k = b.first_param; k < b.first_param + b.param_count; k++)
    if (kvfpga_param(f, k, &p) == KVFPGA_OK && named(p.name, p.name_len, name)) return true;
  return false;
}

// A block's parameter by name: its number (a generic) or its pin's GPIO; `fallback` when it has none.
int64_t param(const kvfpga* f, const kvfpga_block_info& b, const char* name, int64_t fallback) {
  kvfpga_param_info p;
  return find_param(f, b, name, p) ? p.value : fallback;
}

// A text generic into `out` (NUL-terminated, cut to its size); `fallback` when the block has none.
void text_param(const kvfpga* f, const kvfpga_block_info& b, const char* name, char* out, size_t size, const char* fallback) {
  kvfpga_param_info p;
  if (find_param(f, b, name, p) && p.kind == KVFPGA_PARAM_TEXT)
    snprintf(out, size, "%.*s", int(p.text_len), p.text);
  else
    snprintf(out, size, "%s", fallback);
}

bool is(const kvfpga_block_info& b, const char* type) { return named(b.type, b.type_len, type); }

// A block's packet queues (ESP-NOW sends without the tx one): ESP_ERR_NO_MEM when the RAM is not there.
esp_err_t make_queues(Driver& d, bool with_tx) {
  d.rx = xQueueCreate(kPacketDepth, sizeof(Packet));
  if (with_tx) d.tx = xQueueCreate(kPacketDepth, sizeof(Packet));
  return d.rx && (d.tx || !with_tx) ? ESP_OK : ESP_ERR_NO_MEM;
}

// A packet that arrived, from the I/O task or a radio callback: queued, or an overrun when the design is behind.
void arrived(Driver& d, Packet& p, const uint8_t* data, size_t length, const uint8_t* src) {
  p.length = uint16_t(length < kMaxPacket ? length : kMaxPacket);
  if (data != p.data) memcpy(p.data, data, p.length);
  if (src) memcpy(p.src, src, sizeof p.src);
  if (xQueueSend(d.rx, &p, 0) != pdTRUE) d.overrun = true;
}

// ---- PWM (LEDC) ----

esp_err_t start_pwm(Driver& d, const kvfpga* f, const kvfpga_block_info& b) {
  if (ledc_timers_used >= kLedcTimers || ledc_channels_used >= kLedcChannels) return ESP_ERR_NOT_FOUND;
  d.timer = ledc_timer_t(ledc_timers_used);
  d.channel = ledc_channel_t(ledc_channels_used);
  ledc_timer_config_t t = {};
  t.speed_mode = kLedcMode;
  t.duty_resolution = ledc_timer_bit_t(param(f, b, "RES_BITS", 8));
  t.timer_num = d.timer;
  t.freq_hz = uint32_t(param(f, b, "FREQ_HZ", 1000));
  t.clk_cfg = LEDC_AUTO_CLK;
  esp_err_t err = ledc_timer_config(&t);  // ESP_FAIL: FREQ_HZ × 2^RES_BITS beyond what the LEDC's clocks divide to
  if (err != ESP_OK) return err;
  ledc_channel_config_t c = {};
  c.gpio_num = int(param(f, b, "out", -1));
  c.speed_mode = kLedcMode;
  c.channel = d.channel;
  c.timer_sel = d.timer;
  c.duty = 0;
  err = ledc_channel_config(&c);
  if (err == ESP_OK) err = gpio_input_enable(gpio_num_t(c.gpio_num));  // a design may read its PWM's pad
  if (err != ESP_OK) return err;
  ledc_timers_used++;
  ledc_channels_used++;
  d.kind = kPwm;
  return ESP_OK;
}

// ---- UART ----

esp_err_t start_uart(Driver& d, const kvfpga* f, const kvfpga_block_info& b) {
  if (uarts_used >= int(sizeof kUarts / sizeof *kUarts)) return ESP_ERR_NOT_FOUND;
  d.uart = kUarts[uarts_used];
  const int tx = int(param(f, b, "tx", -1)), rx = int(param(f, b, "rx", -1));
  // No TX buffer: uart_tx_chars fills the FIFO or says it is full, and the block holds tx_ready low (never waits).
  esp_err_t err = uart_driver_install(d.uart, kUartRxBuffer, 0, kUartEvents, &d.events, 0);
  if (err != ESP_OK) return err;
  uart_config_t c = {};
  c.baud_rate = int(param(f, b, "BAUD", 115200));
  c.data_bits = UART_DATA_8_BITS;
  c.parity = UART_PARITY_DISABLE;
  c.stop_bits = UART_STOP_BITS_1;
  c.flow_ctrl = UART_HW_FLOWCTRL_DISABLE;
  c.source_clk = UART_SCLK_DEFAULT;
  err = uart_param_config(d.uart, &c);
  if (err == ESP_OK && tx != rx) err = uart_set_pin(d.uart, tx, rx, UART_PIN_NO_CHANGE, UART_PIN_NO_CHANGE);
  if (err == ESP_OK && tx != rx) err = gpio_input_enable(gpio_num_t(tx));  // a design may read its TX pad
  if (err == ESP_OK && tx == rx) {
    // tx and rx on one pad, the UART's loopback: the pad drives TX and also feeds RX through the GPIO matrix.
    err = uart_set_pin(d.uart, tx, UART_PIN_NO_CHANGE, UART_PIN_NO_CHANGE, UART_PIN_NO_CHANGE);
    if (err == ESP_OK) err = gpio_input_enable(gpio_num_t(rx));
    if (err == ESP_OK) esp_rom_gpio_connect_in_signal(rx, UART_PERIPH_SIGNAL(d.uart, SOC_UART_PERIPH_SIGNAL_RX), false);
  }
  if (err != ESP_OK) {
    uart_driver_delete(d.uart);
    return err;
  }
  uarts_used++;
  d.kind = kUart;
  return ESP_OK;
}

// ---- UDP (lwIP, only from the I/O task) ----

esp_err_t start_udp(Driver& d, const kvfpga* f, const kvfpga_block_info& b) {
  const int64_t local = param(f, b, "LOCAL_PORT", 0);
  d.remote_port = uint16_t(param(f, b, "REMOTE_PORT", 0));
  // Kmila's ports (D-HW34): the PC refuses them when it builds the .kbit; a hand-made .kbit meets the same refusal here.
  if (local <= 0 || local > 0xFFFF || local == kmila::kTcpPort || local == kMdnsPort) return ESP_ERR_INVALID_ARG;
  if (esp_err_t err = make_queues(d, true); err != ESP_OK) return err;
  d.kind = kUdp;  // from here stop_driver frees what it took
  d.socket = lwip_socket(AF_INET, SOCK_DGRAM, IPPROTO_UDP);
  if (d.socket < 0) return ESP_ERR_NO_MEM;
  sockaddr_in at = {};
  at.sin_family = AF_INET;
  at.sin_port = htons(uint16_t(local));
  at.sin_addr.s_addr = htonl(INADDR_ANY);
  if (lwip_bind(d.socket, reinterpret_cast<sockaddr*>(&at), sizeof at) != 0) return ESP_ERR_INVALID_STATE;  // port in use
  lwip_fcntl(d.socket, F_SETFL, lwip_fcntl(d.socket, F_GETFL, 0) | O_NONBLOCK);
  return ESP_OK;
}

void udp_io(Driver& d) {
  Packet& p = io_scratch;
  sockaddr_in from = {};
  socklen_t from_len = sizeof from;
  int n;
  while ((n = lwip_recvfrom(d.socket, p.data, kMaxPacket, 0, reinterpret_cast<sockaddr*>(&from), &from_len)) >= 0) {
    d.peer_ip = from.sin_addr.s_addr;
    d.peer_port = ntohs(from.sin_port);
    const uint8_t src[6] = {uint8_t(d.peer_ip), uint8_t(d.peer_ip >> 8), uint8_t(d.peer_ip >> 16), uint8_t(d.peer_ip >> 24),
                            uint8_t(d.peer_port >> 8), uint8_t(d.peer_port)};
    arrived(d, p, p.data, size_t(n), src);
    from_len = sizeof from;
  }
  while (xQueueReceive(d.tx, &p, 0) == pdTRUE) {
    if (d.peer_port == 0) continue;  // nobody sent yet: nobody to answer (as the PC's udp transport)
    sockaddr_in to = {};
    to.sin_family = AF_INET;
    to.sin_addr.s_addr = d.peer_ip;
    to.sin_port = htons(d.remote_port ? d.remote_port : d.peer_port);
    // A datagram lwIP cannot send now is lost, as one lost on the air: UDP promises no more.
    lwip_sendto(d.socket, p.data, p.length, MSG_DONTWAIT, reinterpret_cast<sockaddr*>(&to), sizeof to);
  }
}

// ---- ESP-NOW (the Wi-Fi task calls its callbacks) ----

Packet espnow_scratch;  // the Wi-Fi task's

void espnow_received(const esp_now_recv_info_t* info, const uint8_t* data, int length) {
  if (espnow && length > 0) arrived(*espnow, espnow_scratch, data, size_t(length), info->src_addr);
}

void espnow_sent(const esp_now_send_info_t*, esp_now_send_status_t status) {
  if (!espnow) return;
  espnow->ok = status == ESP_NOW_SEND_SUCCESS;
  espnow->done = true;
  espnow->in_flight = false;
}

esp_err_t start_espnow(Driver& d, const kvfpga*, const kvfpga_block_info&) {
  if (espnow) return ESP_ERR_NOT_FOUND;  // one ESP-NOW per board
  if (esp_err_t err = make_queues(d, false); err != ESP_OK) return err;
  wifi_blocks_radio(true);
  esp_err_t err = esp_now_init();
  if (err == ESP_OK) err = esp_now_register_recv_cb(espnow_received);
  if (err == ESP_OK) err = esp_now_register_send_cb(espnow_sent);
  espnow = &d;
  d.kind = kEspNow;  // stop_driver undoes it, also after a failure here
  return err;
}

// The design's packet to `dest` (its peer added on demand): 1 taken, 0 while the last one is still in flight.
uint32_t espnow_send(Driver& d, const uint8_t* data, uint32_t length, const uint8_t* dest) {
  if (d.in_flight) return 0;
  if (!esp_now_is_peer_exist(dest)) {
    esp_now_peer_info_t peer = {};
    memcpy(peer.peer_addr, dest, 6);
    peer.channel = 0;  // the radio's current channel: Kmila's network's, or 1 unjoined
    peer.ifidx = WIFI_IF_STA;
    if (esp_now_add_peer(&peer) == ESP_ERR_ESPNOW_FULL) {
      // The peer table is full (20): it empties, and the peers a design still talks to come back on their next send.
      esp_now_peer_info_t old;
      while (esp_now_fetch_peer(true, &old) == ESP_OK) esp_now_del_peer(old.peer_addr);
      esp_now_add_peer(&peer);
    }
  }
  d.in_flight = true;
  if (const esp_err_t err = esp_now_send(dest, data, length); err != ESP_OK) {
    // Not even on the air: finished and unconfirmed, as the design reads it at tx_done. Why is said at the stop (the
    // FPGA task does not log).
    d.refused++;
    d.last_refusal = err;
    d.in_flight = false;
    d.ok = false;
    d.done = true;
  }
  return 1;
}

// ---- BLE (the Nordic UART Service, on NimBLE: Bluedroid does not fit beside Wi-Fi and Kmila) ----

struct BleServerEvents : NimBLEServerCallbacks {
  void onConnect(NimBLEServer*, NimBLEConnInfo&) override { ble_connected = true; }
  void onDisconnect(NimBLEServer*, NimBLEConnInfo&, int) override { ble_connected = false; }  // it advertises again
};

struct BleRxEvents : NimBLECharacteristicCallbacks {
  Packet p;  // the BLE host task's
  void onWrite(NimBLECharacteristic* c, NimBLEConnInfo&) override {
    const NimBLEAttValue value = c->getValue();
    if (ble && value.size() > 0) arrived(*ble, p, value.data(), value.size(), nullptr);
  }
};

BleServerEvents ble_server_events;
BleRxEvents ble_rx_events;

esp_err_t start_ble(Driver& d, const kvfpga* f, const kvfpga_block_info& b) {
  if (ble) return ESP_ERR_NOT_FOUND;  // one BLE peripheral per board
  if (esp_err_t err = make_queues(d, true); err != ESP_OK) return err;
  char name[30];
  text_param(f, b, "NAME", name, sizeof name, "kmila");
  DEBUG_LOG(1, "fpga: BLE starting as %s, %u bytes of heap free (largest %u)", name, unsigned(esp_get_free_heap_size()),
            unsigned(heap_caps_get_largest_free_block(MALLOC_CAP_8BIT)));
  if (!NimBLEDevice::init(name)) return ESP_ERR_NO_MEM;  // the stack did not start: its RAM is the usual cause
  ble = &d;
  d.kind = kBle;  // stop_driver ends the stack from here
  NimBLEDevice::setMTU(247);  // room for a 244-byte notification when the central agrees
  NimBLEServer* server = NimBLEDevice::createServer();
  server->setCallbacks(&ble_server_events, false);
  server->advertiseOnDisconnect(true);  // the next central finds it again
  NimBLEService* service = server->createService(kNusService);
  NimBLECharacteristic* rx = service->createCharacteristic(kNusRx, NIMBLE_PROPERTY::WRITE | NIMBLE_PROPERTY::WRITE_NR);
  rx->setCallbacks(&ble_rx_events);
  ble_tx = service->createCharacteristic(kNusTx, NIMBLE_PROPERTY::NOTIFY);
  server->start();
  NimBLEAdvertising* advertising = NimBLEDevice::getAdvertising();
  advertising->setName(name);
  advertising->addServiceUUID(kNusService);
  advertising->enableScanResponse(true);
  if (!advertising->start()) return ESP_FAIL;
  DEBUG_LOG(1, "fpga: BLE advertising, %u bytes of heap free", unsigned(esp_get_free_heap_size()));
  return ESP_OK;
}

void ble_io(Driver& d) {
  Packet& p = io_scratch;
  // Without a central connected, a notification has nowhere to go and is dropped (as a radio drops it).
  while (xQueueReceive(d.tx, &p, 0) == pdTRUE)
    if (ble_connected && ble_tx) ble_tx->notify(p.data, p.length);
}

// ---- Each type's operations, in one table ----

// What the FPGA task's kvfpga_block_io calls per type, and what the I/O task and blocks_stop do. A null entry: the type
// has nothing to do there (send: taken; receive: nothing; status: no bits of its own).
struct Ops {
  const char* type;  // the component's name in the .kbit
  esp_err_t (*start)(Driver&, const kvfpga*, const kvfpga_block_info&);
  uint32_t (*send)(Driver&, const uint8_t* data, uint32_t length, const uint8_t* dest);
  uint32_t (*receive)(Driver&, uint8_t* data, uint32_t capacity, uint8_t* src);
  uint32_t (*status)(Driver&);
  void (*io)(Driver&);  // a pass of the I/O task (core 0): what may not run on the FPGA's
  void (*stop)(Driver&);
};

// UDP and BLE: the I/O task sends the packet. Full: the block holds tx_ready low.
uint32_t queue_send(Driver& d, const uint8_t* data, uint32_t length, const uint8_t*) {
  fpga_scratch.length = uint16_t(length);
  memcpy(fpga_scratch.data, data, length);
  return xQueueSend(d.tx, &fpga_scratch, 0) == pdTRUE ? 1 : 0;
}

// UDP, ESP-NOW and BLE: a packet that arrived, with its source.
uint32_t queue_receive(Driver& d, uint8_t* data, uint32_t capacity, uint8_t* src) {
  if (xQueueReceive(d.rx, &fpga_scratch, 0) != pdTRUE) return 0;
  const uint32_t n = fpga_scratch.length < capacity ? fpga_scratch.length : capacity;
  memcpy(data, fpga_scratch.data, n);
  if (src) memcpy(src, fpga_scratch.src, 6);
  return n;
}

uint32_t uart_send(Driver& d, const uint8_t* data, uint32_t length, const uint8_t*) {
  return uart_tx_chars(d.uart, reinterpret_cast<const char*>(data), length) == int(length) ? 1 : 0;
}

uint32_t uart_receive(Driver& d, uint8_t* data, uint32_t capacity, uint8_t*) {
  const int n = uart_read_bytes(d.uart, data, capacity, 0);
  return n > 0 ? uint32_t(n) : 0;
}

uint32_t uart_status(Driver& d) {
  uint32_t events = 0;
  uart_event_t e;
  while (xQueueReceive(d.events, &e, 0) == pdTRUE)
    if (e.type == UART_FIFO_OVF || e.type == UART_BUFFER_FULL) {
      events |= KVFPGA_IO_OVERRUN;
      uart_flush_input(d.uart);  // what was lost is lost; what comes next is whole
    }
  return events;
}

uint32_t udp_status(Driver&) { return wifi_has_network() ? KVFPGA_IO_LINK : 0; }

uint32_t ble_status(Driver&) { return ble_connected ? KVFPGA_IO_LINK : 0; }

uint32_t espnow_status(Driver& d) {
  if (!d.done) return 0;
  d.done = false;
  return KVFPGA_IO_TX_DONE | (d.ok ? KVFPGA_IO_TX_OK : 0);
}

void stop_pwm(Driver& d) {
  ledc_stop(kLedcMode, d.channel, 0);
  ledc_timer_pause(kLedcMode, d.timer);
}

void stop_uart(Driver& d) { uart_driver_delete(d.uart); }

// The send in flight ends first: esp_now_deinit with one in flight races the Wi-Fi task, which at the send's end calls
// the callback deinit has just cleared (a jump to 0 and a panic, about once in 120 stops on 0.7.0; core dump in NOTAS,
// 2026-12-23). The FPGA task has stopped (stop_run), so nothing sends meanwhile; one tick more lets the Wi-Fi task
// leave the callback that ended it.
void stop_espnow(Driver& d) {
  const uint32_t start = millis();
  while (d.in_flight && millis() - start < kEspNowSendEndMs) vTaskDelay(1);
  if (d.in_flight)
    DEBUG_LOG(2, "ESP-NOW: its last send did not end within %u ms; stopping it anyway (the board may restart)",
              unsigned(kEspNowSendEndMs));
  vTaskDelay(1);
  if (d.refused)
    DEBUG_LOG(2, "ESP-NOW: the radio refused %u of the design's sends, the last with %s", unsigned(d.refused),
              esp_err_to_name(d.last_refusal));
  esp_now_deinit();
  espnow = nullptr;
  wifi_blocks_radio(false);
}

void stop_ble(Driver&) {
  ble = nullptr;
  ble_connected = false;
  ble_tx = nullptr;
  NimBLEDevice::deinit(true);  // the stack and its objects go; the controller's memory stays for the next run
}

// By Kind: start_* sets d.kind once the driver holds something stop must free.
const Ops kOps[] = {
    {nullptr, nullptr, nullptr, nullptr, nullptr, nullptr, nullptr},  // kNone
    {"kmila_pwm", start_pwm, nullptr, nullptr, nullptr, nullptr, stop_pwm},
    {"kmila_uart", start_uart, uart_send, uart_receive, uart_status, nullptr, stop_uart},
    {"kmila_udp", start_udp, queue_send, queue_receive, udp_status, udp_io, nullptr},
    {"kmila_espnow", start_espnow, espnow_send, queue_receive, espnow_status, nullptr, stop_espnow},
    {"kmila_ble", start_ble, queue_send, queue_receive, ble_status, ble_io, stop_ble},
};
static_assert(sizeof kOps / sizeof *kOps == kBle + 1, "one entry per Kind, in its order");

const Ops& ops(const Driver& d) { return kOps[d.kind]; }

// ---- The I/O task (core 0) ----

void io_main(void*) {
  while (io_run) {
    for (size_t i = 0; i < driver_count; i++)
      if (ops(drivers[i]).io) ops(drivers[i]).io(drivers[i]);
    vTaskDelay(1);  // 1 ms: a packet waits at most that long either way
  }
  xSemaphoreGive(io_done);
  vTaskDelete(nullptr);
}

esp_err_t start_io_task() {
  if (!io_done) io_done = xSemaphoreCreateBinary();
  if (!io_done) return ESP_ERR_NO_MEM;
  io_run = true;
  if (xTaskCreatePinnedToCore(io_main, "kmila-blocks", kIoStack, nullptr, kIoPriority, &io_task, kIoCore) != pdPASS) {
    io_run = false;
    io_task = nullptr;
    return ESP_ERR_NO_MEM;
  }
  return ESP_OK;
}

// ---- The kvfpga_block_io the FPGA task calls ----

uint32_t io_send(void*, uint32_t block, const uint8_t* data, uint32_t length, const uint8_t* dest) {
  if (block >= driver_count || !ops(drivers[block]).send) return 1;
  return ops(drivers[block]).send(drivers[block], data, length, dest);
}

uint32_t io_receive(void*, uint32_t block, uint8_t* data, uint32_t capacity, uint8_t* src) {
  if (block >= driver_count || !ops(drivers[block]).receive) return 0;
  return ops(drivers[block]).receive(drivers[block], data, capacity, src);
}

uint32_t io_status(void*, uint32_t block) {
  if (block >= driver_count) return 0;
  Driver& d = drivers[block];
  uint32_t events = ops(d).status ? ops(d).status(d) : 0;
  if (d.overrun) {
    events |= KVFPGA_IO_OVERRUN;
    d.overrun = false;
  }
  return events;
}

void io_pwm(void*, uint32_t block, uint32_t duty, uint32_t enable) {
  if (block >= driver_count || drivers[block].kind != kPwm) return;
  ledc_set_duty(kLedcMode, drivers[block].channel, enable ? duty : 0);
  ledc_update_duty(kLedcMode, drivers[block].channel);
}

const kvfpga_block_io kIo = {nullptr, io_send, io_receive, io_status, io_pwm};

void stop_driver(Driver& d) {
  if (ops(d).stop) ops(d).stop(d);
  if (d.socket >= 0) lwip_close(d.socket);  // after the I/O task stopped (blocks_stop)
  if (d.rx) vQueueDelete(d.rx);
  if (d.tx) vQueueDelete(d.tx);
  d = Driver{};
}

// The table's entry for a block's type; null for a type this board does not have.
const Ops* ops_for(const kvfpga_block_info& b) {
  for (const Ops& o : kOps)
    if (o.type && is(b, o.type)) return &o;
  return nullptr;
}

}  // namespace

const kvfpga_block_io* blocks_io() { return &kIo; }

AckStatus blocks_start(const kvfpga* f, FpgaProblemRecord& p) {
  blocks_stop();
  const uint32_t n = kvfpga_block_count(f);
  if (n > kMaxBlocks) return p.set(kProblemBlockStart, kMaxBlocks, uint32_t(ESP_ERR_NO_MEM));
  bool needs_io = false;
  for (uint32_t i = 0; i < n; i++) {
    kvfpga_block_info b;
    kvfpga_block(f, i, &b);
    driver_count = i + 1;
    Driver& d = drivers[i];
    const Ops* o = ops_for(b);
    esp_err_t err = o ? o->start(d, f, b) : ESP_ERR_NOT_SUPPORTED;
    needs_io = needs_io || ops(d).io;
    if (err == ESP_OK && i + 1 == n && needs_io) err = start_io_task();
    if (err != ESP_OK) {
      DEBUG_LOG(2, "fpga: block %u (%.*s) did not start: %s", unsigned(i), int(b.type_len), b.type, esp_err_to_name(err));
      blocks_stop();
      return p.set(kProblemBlockStart, i, uint32_t(err));
    }
  }
  return kOk;
}

void blocks_stop() {
  if (io_task) {
    io_run = false;
    xSemaphoreTake(io_done, portMAX_DELAY);  // a pass of the task is bounded: it ends within a few ms
    io_task = nullptr;
  }
  for (size_t i = 0; i < driver_count; i++) stop_driver(drivers[i]);
  driver_count = 0;
  ledc_timers_used = ledc_channels_used = uarts_used = 0;
}

}  // namespace bridge
