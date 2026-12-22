// The board's drivers for the FPGA's blocks (HW-E6 E6.5, docs/BLOQUES.md): one kvfpga_block_io whose functions reach
// each block's driver by its index. The edge logic (valid/ready, packets) is the core's (kvfpga_blocks); a driver only
// moves bytes, never waits: the FPGA task calls these inside its edges. Each block type is one Driver kind: a new
// peripheral adds a kind, nothing else changes.
#include <Arduino.h>
#include <driver/gpio.h>
#include <driver/ledc.h>
#include <driver/uart.h>
#include <esp_rom_gpio.h>
#include <hal/uart_periph.h>
#include <string.h>

#include "bridge.h"
#include "kmila_fpga.h"

namespace bridge {

namespace {

constexpr size_t kMaxBlocks = 8;
constexpr ledc_mode_t kLedcMode = LEDC_HIGH_SPEED_MODE;
constexpr int kLedcTimers = 4, kLedcChannels = 8;
constexpr int kUartRxBuffer = 1024, kUartEvents = 16;
const uart_port_t kUarts[] = {UART_NUM_1, UART_NUM_2};  // UART0 is Kmila's (D-HW34)

enum Kind : uint8_t { kNone, kPwm, kUart };

struct Driver {
  Kind kind = kNone;
  // PWM
  ledc_channel_t channel = LEDC_CHANNEL_0;
  ledc_timer_t timer = LEDC_TIMER_0;
  // UART
  uart_port_t uart = UART_NUM_1;
  QueueHandle_t events = nullptr;
};

Driver drivers[kMaxBlocks];
size_t driver_count = 0;
int ledc_timers_used = 0, ledc_channels_used = 0, uarts_used = 0;

// A block's parameter by name: its number (a generic) or its pin's GPIO; `fallback` when it has none.
int64_t param(const kvfpga* f, const kvfpga_block_info& b, const char* name, int64_t fallback) {
  for (uint32_t k = b.first_param; k < b.first_param + b.param_count; k++) {
    kvfpga_param_info p;
    if (kvfpga_param(f, k, &p) == KVFPGA_OK && p.name_len == strlen(name) && memcmp(p.name, name, p.name_len) == 0)
      return p.value;
  }
  return fallback;
}

bool is(const kvfpga_block_info& b, const char* type) {
  return b.type_len == strlen(type) && memcmp(b.type, type, b.type_len) == 0;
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
  if (err != ESP_OK) return err;
  ledc_timers_used++;
  ledc_channels_used++;
  d.kind = kPwm;
  return ESP_OK;
}

void stop_pwm(Driver& d) {
  ledc_stop(kLedcMode, d.channel, 0);
  ledc_timer_pause(kLedcMode, d.timer);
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

void stop_uart(Driver& d) { uart_driver_delete(d.uart); }

// ---- The kvfpga_block_io the FPGA task calls ----

uint32_t io_send(void*, uint32_t block, const uint8_t* data, uint32_t length, const uint8_t*) {
  if (block >= driver_count) return 1;
  Driver& d = drivers[block];
  if (d.kind == kUart) return uart_tx_chars(d.uart, reinterpret_cast<const char*>(data), length) == int(length) ? 1 : 0;
  return 1;
}

uint32_t io_receive(void*, uint32_t block, uint8_t* data, uint32_t capacity, uint8_t*) {
  if (block >= driver_count) return 0;
  Driver& d = drivers[block];
  if (d.kind == kUart) {
    const int n = uart_read_bytes(d.uart, data, capacity, 0);
    return n > 0 ? uint32_t(n) : 0;
  }
  return 0;
}

uint32_t io_status(void*, uint32_t block) {
  if (block >= driver_count) return 0;
  Driver& d = drivers[block];
  uint32_t events = 0;
  if (d.kind == kUart) {
    uart_event_t e;
    while (xQueueReceive(d.events, &e, 0) == pdTRUE)
      if (e.type == UART_FIFO_OVF || e.type == UART_BUFFER_FULL) {
        events |= KVFPGA_IO_OVERRUN;
        uart_flush_input(d.uart);  // what was lost is lost; what comes next is whole
      }
  }
  return events;
}

void io_pwm(void*, uint32_t block, uint32_t duty, uint32_t enable) {
  if (block >= driver_count || drivers[block].kind != kPwm) return;
  ledc_set_duty(kLedcMode, drivers[block].channel, enable ? duty : 0);
  ledc_update_duty(kLedcMode, drivers[block].channel);
}

const kvfpga_block_io kIo = {nullptr, io_send, io_receive, io_status, io_pwm};

}  // namespace

const kvfpga_block_io* blocks_io() { return &kIo; }

AckStatus blocks_start(const kvfpga* f, FpgaProblemRecord& p) {
  blocks_stop();
  const uint32_t n = kvfpga_block_count(f);
  if (n > kMaxBlocks) return p.set(kProblemBlockStart, kMaxBlocks, uint32_t(ESP_ERR_NO_MEM));
  for (uint32_t i = 0; i < n; i++) {
    kvfpga_block_info b;
    kvfpga_block(f, i, &b);
    Driver& d = drivers[i];
    d = Driver{};
    driver_count = i + 1;
    esp_err_t err = is(b, "kmila_pwm")    ? start_pwm(d, f, b)
                    : is(b, "kmila_uart") ? start_uart(d, f, b)
                                          : ESP_ERR_NOT_SUPPORTED;
    if (err != ESP_OK) {
      DEBUG_LOG(2, "fpga: block %u (%.*s) did not start: %s", unsigned(i), int(b.type_len), b.type, esp_err_to_name(err));
      blocks_stop();
      return p.set(kProblemBlockStart, i, uint32_t(err));
    }
  }
  return kOk;
}

void blocks_stop() {
  for (size_t i = 0; i < driver_count; i++) {
    Driver& d = drivers[i];
    if (d.kind == kPwm) stop_pwm(d);
    if (d.kind == kUart) stop_uart(d);
    d = Driver{};
  }
  driver_count = 0;
  ledc_timers_used = ledc_channels_used = uarts_used = 0;
}

}  // namespace bridge
