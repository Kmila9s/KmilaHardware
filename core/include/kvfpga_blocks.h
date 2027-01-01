/* The board's blocks around the virtual FPGA (HW-E6, docs/BLOQUES.md, D-HW31/D-HW32): the edge logic of each block
 * type, written once for the board and the PC. The core stays closed: a block's ports are ports of the .kbit
 * (directions 3 and 4) that this code writes and reads; what a block sends or receives goes through a transport the
 * host gives (on the ESP32 its drivers, on the PC virtual transports). No dynamic memory: the caller gives the arena.
 *
 * Each rising edge of the design's clock is one call, kvfpga_blocks_edge(), the same on the board and the PC:
 *   1. it reads what the design drives into the blocks, settled before the edge;
 *   2. it raises the clock and settles: the design takes its edge, still seeing the blocks' old outputs;
 *   3. each block takes its edge: handshakes, packets, transport;
 *   4. it settles again when a block's output changed: the new outputs reach the design.
 * Bytes move with valid/ready: one passes at the edge where both are 1; last marks a packet's final byte. */
#ifndef KVFPGA_BLOCKS_H
#define KVFPGA_BLOCKS_H

#include "kvfpga.h"

#ifdef __cplusplus
extern "C" {
#endif

/* A port of a block type, in the order a .kbit lists them (after clk, which is the design's clock). `width` 0: the
 * value of the generic `width_generic`. host/Kmila.Hardware.Boards/HardBlocks.cs says the same; a test compares. */
typedef struct kvfpga_block_port_info {
  const char* name;
  uint32_t to_block; /* 1: the design drives it (direction 4); 0: the block does (direction 3) */
  uint32_t width;
  const char* width_generic;
} kvfpga_block_port_info;

typedef struct kvfpga_block_type_info {
  const char* name;
  uint32_t port_count;
  const kvfpga_block_port_info* ports;
  uint32_t max_packet; /* the longest packet it sends or receives, in bytes (0: no bytes) */
} kvfpga_block_type_info;

/* The longest packet of any block type (UDP's): a host's buffer of this size takes any block's packet. */
#define KVFPGA_BLOCK_MAX_PACKET 512u

KVFPGA_API uint32_t kvfpga_block_type_count(void);
/* Block type `index`, or NULL past the last. */
KVFPGA_API const kvfpga_block_type_info* kvfpga_block_type(uint32_t index);

/* What a transport reports for a block, since its last answer (it clears the events it reported). */
#define KVFPGA_IO_LINK 1u    /* udp: the board has a network; ble: a central is connected (a state, not an event) */
#define KVFPGA_IO_TX_DONE 2u /* espnow: the radio finished the last packet sent */
#define KVFPGA_IO_TX_OK 4u   /* with TX_DONE: the destination confirmed it */
#define KVFPGA_IO_OVERRUN 8u /* uart: bytes received were lost */

/* The host's side of the blocks. Any function may be NULL: send then takes and drops, receive has nothing, status
 * reports nothing, pwm does nothing. `block` is the block's index in the .kbit. */
typedef struct kvfpga_block_io {
  void* user;
  /* A packet the design finished (the UART: one byte). 1: taken. 0: busy; the block keeps it, holds tx_ready at 0
   * and offers it again at the next edge. `dest`: ESP-NOW's 6-byte MAC, else NULL. */
  uint32_t (*send)(void* user, uint32_t block, const uint8_t* data, uint32_t length, const uint8_t* dest);
  /* The next packet received (the UART: the bytes waiting), at most `capacity` bytes, and its source in `src` (ESP-NOW:
   * 6 bytes): its length, 0 when there is none. */
  uint32_t (*receive)(void* user, uint32_t block, uint8_t* data, uint32_t capacity, uint8_t* src);
  uint32_t (*status)(void* user, uint32_t block);
  /* PWM: the duty and enable the design sets, when they change (and once at the first edge). */
  void (*pwm)(void* user, uint32_t block, uint32_t duty, uint32_t enable);
} kvfpga_block_io;

typedef struct kvfpga_blocks kvfpga_blocks;

/* Bytes of arena (8-byte aligned) the blocks of `f` need; 0 when it has none. */
KVFPGA_API uint32_t kvfpga_blocks_measure(const kvfpga* f);

/* Checks each block of `f` against its type (KVFPGA_E_BLOCK_TYPE, KVFPGA_E_BLOCK_PORT) and sets its outputs to their
 * power-up values (tx_ready 1, the rest 0): settle afterwards. NULL on failure, with the cause in `error`. */
KVFPGA_API kvfpga_blocks* kvfpga_blocks_open(kvfpga* f, void* arena, uint32_t arena_bytes, kvfpga_error* error);

/* One rising edge of the design's clock, input `clock_port` (steps 1 to 4 above). The falling edge is the host's:
 * set the clock to 0 and settle, as without blocks. */
KVFPGA_API int32_t kvfpga_blocks_edge(kvfpga_blocks* b, uint32_t clock_port, const kvfpga_block_io* io,
                                      kvfpga_error* error);

#ifdef __cplusplus
}
#endif

#endif /* KVFPGA_BLOCKS_H */
