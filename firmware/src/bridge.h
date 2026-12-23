// What the bridge firmware's files share (docs/ARQUITECTURA.md). One file per area:
//   main.cpp   setup/loop, the session and the dispatch of each order;
//   io.cpp     pins, the board clock and the 7-segment displays (revisions 0 and 1);
//   links.cpp  the USB serial and the TCP connections: frames in and out, AUTH and signed frames, the baud rate;
//   wifi.cpp   Wi-Fi (station, own network, auto), its settings and the paired PCs in the NVS, mDNS;
//   fpga.cpp   the FPGA on the board (revision 3): the .kbit in the flash, its run in a task of its own, autorun.
//   periodic_timer.cpp  the microsecond GPTimer that io.cpp and fpga.cpp share.
// The plain logic lives in lib/kmila_* and is tested on the PC; these files wire it to the ESP32.
#pragma once
#include <Arduino.h>

#include <initializer_list>

#include "kmila_fpga.h"
#include "kmila_link.h"
#include "kmila_pins.h"
#include "kmila_proto.h"

#if defined(KMILA_BOARD_ESP32_DEVKITC)
#include "board_esp32_devkitc.h"
#else
#error "No board selected: build with -DKMILA_BOARD_<ID> (see platformio.ini)."
#endif

#ifndef KMILA_VARIANT_DEBUG
#error "Build with -DKMILA_VARIANT_DEBUG=1 (debug) or 0 (raw)."
#endif
#ifndef KMILA_BAUD
#define KMILA_BAUD 115200
#endif

namespace bridge {

using namespace kmila;

// With no frame from the session's owner for this long (Kmila pings every second during a run), the session ends.
constexpr uint32_t kSessionTimeoutMs = 3000;
// The same over Wi-Fi: under load the ESP32's Wi-Fi stalls for seconds and TCP recovers by itself (bench, 2026-12-18:
// up to 9.7 s at 10 kHz). A clean close, BYE or a lost network still end the session at once.
constexpr uint32_t kWifiSessionTimeoutMs = 15000;
// Input pins (the bridge's and the FPGA's): 5 ms debounce in the debug variant; the raw one takes every change.
constexpr uint32_t kInputDebounceUs = KMILA_VARIANT_DEBUG ? 5000 : 0;
// The fastest baud SET_BAUD accepts (the CP2102 of the homelab's board was measured clean up to here, HW-E2).
constexpr uint32_t kMaxBaud = 921600;

// Counters of the debug variant's STATS (revision 2 adds bad tags and reconnections).
struct Counters {
  uint32_t frames_ok = 0, frames_bad_crc = 0, writes = 0, edges = 0, bad_tags = 0, reconnects = 0;
};
extern Counters counters;


// ---- main.cpp ----
extern SessionGate gate;
// Handles one order from `link` (called by links.cpp for every frame that decoded).
void handle(Link link, const Frame& f);
// Ends the session: the bridge's pins to input, clock stopped, displays off, a TCP owner disconnected, USB back to its
// baud. The FPGA on the board keeps running with its pins (D-HW29).
void end_session(const char* why);

// ---- links.cpp ----
void links_begin();
// Reads every link and hands each frame to handle(); accepts and closes TCP connections.
void links_poll();
// Sends on the link of the order being handled; outside an order, on the session's owner (else USB).
void send(uint8_t type, uint8_t seq, const uint8_t* body, uint8_t len);
void send_to(Link link, uint8_t type, uint8_t seq, const uint8_t* body, uint8_t len);
void ack(uint8_t order_seq, AckStatus status);
// The board's own counter for its spontaneous messages (INPUT, CLOCK, LOG, STATS, DISPLAY_TRACE).
uint8_t next_seq();
bool link_authenticated(Link link);
// A fresh challenge for a TCP link's hello (16 bytes, kept for its AUTH).
const uint8_t* new_challenge(Link link);
void auth(Link link, const Frame& f);
void close_link(Link link);
// The TCP server follows the network: on when the board has an address (station or own network), off otherwise.
void tcp_server(bool on);
void set_baud(const Frame& f);
// The USB link back to KMILA_BAUD (end of a session, or a SET_BAUD nobody confirmed).
void usb_default_baud();
void links_loop();

// ---- io.cpp ----
void io_begin();
void io_loop();
// The bridge's pins back to input, the clock stopped, the displays off (RESET, and the end of a session). The FPGA's
// pins are not the bridge's: only FPGA_STOP and FPGA_ERASE release them.
void release_all();
// The board's pin rules (its tables in board_<id>.h) and who owns each pin, shared by the bridge and the FPGA.
bool pin_allowed(uint8_t pin, uint8_t mode);
PinOwners& pin_owners();
// An input in protocol mode `mode` (its pull), and a pin back to a plain input.
void set_input_mode(uint8_t pin, uint8_t mode);
void release_pin_to_input(uint8_t pin);
// The capabilities byte and the 10 bytes after it in HELLO_REPLY (revision 1), with the Wi-Fi bits of revision 2.
void put_caps(uint8_t* out);
void config_pin(const Frame& f);
void write_pins(const Frame& f);
void clock_start(const Frame& f);
void clock_done(const Frame& f);
void clock_stop_and_report(const Frame& f);
void display_config(const Frame& f);
void display_digits(const Frame& f);
void display_feed(const Frame& f);

// ---- fpga.cpp ----
// Mounts the flash, and runs the stored .kbit when its autorun is set (no session needed).
void fpga_begin();
// Ends what the FPGA task finished by itself (its cycles, or a core error): its pins back to input.
void fpga_loop();
// The flash holds a .kbit store (HELLO's capability bit 7).
bool fpga_available();
// The FPGA runs: the bridge's pin, clock and display orders get FPGA_RUNNING.
bool fpga_running();
// FPGA_LOAD_BEGIN … FPGA_WATCH.
void fpga_handle(const Frame& f);

// ---- blocks.cpp ----
// The drivers of the design's board blocks (HW-E6, docs/BLOQUES.md), as the core's kvfpga_block_io: started for a run
// (kOk, or problem 17 with the block and its esp_err_t) and stopped when it ends; the FPGA task calls the io.
const kvfpga_block_io* blocks_io();
AckStatus blocks_start(const kvfpga* f, FpgaProblemRecord& p);
void blocks_stop();

// ---- wifi.cpp ----
void wifi_begin();
void wifi_loop();
const PairingTable& paired_pcs();
// Kmila's Wi-Fi has a network the design's UDP can use: joined (with an address) or its own network.
bool wifi_has_network();
// A design's ESP-NOW block needs the radio (true) or no longer does: the station stays on across Kmila's mode changes,
// and Kmila's own mode comes back when it ends (D-HW34).
void wifi_blocks_radio(bool on);
void wifi_scan(const Frame& f);
void wifi_config(const Frame& f);
void wifi_status(const Frame& f);
void wifi_forget(const Frame& f);
void pair(const Frame& f);
void unpair(const Frame& f);
void wifi_drop(const Frame& f);
// A TCP session began or ended: Wi-Fi power saving off while it lasts (mDNS's «busy» follows the gate in wifi_loop).
void wifi_session(bool tcp_session_open);

#if KMILA_VARIANT_DEBUG
void log_line(uint8_t level, const char* text);
#define DEBUG_LOG(level, ...)                   \
  do {                                          \
    char line_[200]; /* log_line's longest */   \
    snprintf(line_, sizeof line_, __VA_ARGS__); \
    ::bridge::log_line(level, line_);           \
  } while (0)
#else
#define DEBUG_LOG(level, ...) \
  do {                        \
  } while (0)
#endif

}  // namespace bridge
