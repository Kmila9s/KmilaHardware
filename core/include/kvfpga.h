/* kvfpga: the virtual FPGA core of KmilaHardware (HW-E4; docs/KVFPGA.md). It runs a «Kmila bitstream» (.kbit,
 * formats 1, 2 and 4): a synthesized design as word-level cells, evaluated as an FPGA would run it. Format 2 (HW-E6) adds
 * the board's blocks (docs/BLOQUES.md): the core only holds their ports, which the host writes and reads at each edge
 * (D-HW31, D-HW32); it calls nothing outside itself. Format 4 (HW-E10) gives ports an enable: a tri-state output and
 * an inout (D-HW38, D-HW39); the host reads each one's data and enable, and writes an inout's outside value.
 *
 * One implementation for every place it runs: Kmila's native library (P/Invoke, M-FPGA-Kmila), the ESP32 firmware
 * (M-FPGA-placa) and, later, Wasm. No dynamic memory and nothing but the C library: the caller gives the arena, sized
 * by kvfpga_measure(). Every check that keeps memory safe runs when the image is opened, so a .kbit that opens cannot
 * make the core read or write outside its arena, whatever it holds. Every failure comes back as a kvfpga_error that
 * kvfpga_describe() turns into a sentence saying what, where and why (rule 25). */
#ifndef KVFPGA_H
#define KVFPGA_H

#include <stddef.h>
#include <stdint.h>

#if defined(_WIN32) && defined(KVFPGA_SHARED)
#define KVFPGA_API __declspec(dllexport)
#elif defined(KVFPGA_SHARED)
#define KVFPGA_API __attribute__((visibility("default")))
#else
#define KVFPGA_API
#endif

#ifdef __cplusplus
extern "C" {
#endif

/* Format 1: a design without the board's blocks, what every core since HW-E4 runs. Format 2: with them; its header has
 * an 8-byte extension (the counts of blocks and parameters), so its sections start at byte 72. Format 4: a port with an
 * enable; format 2's header, whose last word of the first 64 bytes (reserved, 0, in formats 1 and 2) counts the drivers,
 * a section after the parameters. Format 3 is not used: this core refuses it as it refuses any format it does not run. */
#define KVFPGA_FORMAT_VERSION 1u
#define KVFPGA_FORMAT_BLOCKS 2u
#define KVFPGA_FORMAT_TRISTATE 4u
#define KVFPGA_HEADER_BYTES 64u
#define KVFPGA_HEADER_V2_BYTES 72u
/* Passes of one settle before it is an oscillation (docs/KVFPGA.md «Modelo de ejecución»). A ripple counter of N
 * flip-flops needs N + 1. */
#define KVFPGA_MAX_PASSES 256u

typedef enum kvfpga_status {
  KVFPGA_OK = 0,
  KVFPGA_E_SHORT = 1,        /* fewer bytes (got) than the header or than the header says (expected) */
  KVFPGA_E_MAGIC = 2,        /* not a .kbit */
  KVFPGA_E_VERSION = 3,      /* format version (got) this core does not run (expected) */
  KVFPGA_E_CRC = 4,          /* CRC32 of the payload (got) is not the header's (expected) */
  KVFPGA_E_LAYOUT = 5,       /* the sections end at byte (got); the header says the file has (expected) */
  KVFPGA_E_VECTOR = 6,       /* vector `index` has width 0 or ends at word (got) past the state (expected) */
  KVFPGA_E_OPERAND = 7,      /* element `index`, field `field`, names vector, memory or port (got) of (expected) */
  KVFPGA_E_WIDTH = 8,        /* element `index`, field `field`, has width (got); it must be (expected) */
  KVFPGA_E_OPCODE = 9,       /* instruction `index` has an unknown operation (op) */
  KVFPGA_E_BITFIELD = 10,    /* element `index`, field `field`: bit (got) is past its width (expected) */
  KVFPGA_E_OVERLAP = 11,     /* instruction `index` writes y over the words of operand `field` */
  KVFPGA_E_MEMORY = 12,      /* memory `index` ends at word (got) past the memory area (expected), or has no rows */
  KVFPGA_E_NAME = 13,        /* element `index` has a name ending at byte (got) past the names section (expected) */
  KVFPGA_E_ALIGN = 14,       /* the image is not 4-byte aligned, or the arena 8-byte aligned (field) */
  KVFPGA_E_ARENA = 15,       /* the arena has (got) bytes; this design needs (expected) */
  KVFPGA_E_PORT = 16,        /* port `index` does not exist (expected = port count) */
  KVFPGA_E_DIRECTION = 17,   /* port `index` (direction got) does not take values: only inputs, a block's outputs and an
                                 inout's outside do; or, for kvfpga_driver, it has no enable */
  KVFPGA_E_OSCILLATION = 18, /* the design did not settle in (expected) passes; `kind` `index` changed last */
  KVFPGA_E_BLOCK_PORT = 19,   /* a port with a block's direction (got) that no block lists (kind PORT), or a block that
                                 lists port (got), which is not a block's port or another block's (kind BLOCK) */
  KVFPGA_E_BLOCK_TYPE = 20,   /* block `index` is of a type this core does not run (kvfpga_blocks.h) */
  KVFPGA_E_BLOCK_SHAPE = 21,  /* block `index` of type `op` (kvfpga_block_type): its ports do not match the type's: their
                                 count (field NONE: expected, got), or its port (got, counted in the block) by name
                                 (field PORT), direction (field DIRECTION) or width (field VECTOR: expected, got) */
  /* A recording (kvfpga_record.h, docs/GRABACION.md): */
  KVFPGA_E_RECORD = 22,         /* damaged at byte (got) of (expected): record type `op` unknown, or a record that
                                   names port (index) that is not an input (field PORT) or block (index) the design has
                                   not (field KIND) */
  KVFPGA_E_RECORD_VERSION = 23, /* the recording is version (got); this core replays (expected) */
  KVFPGA_E_RECORD_KBIT = 24,    /* made with the .kbit of CRC32 (expected); the one given is (got) */
  KVFPGA_E_DIVERGED = 25,       /* the replay differs from the recording: `op` is KVFPGA_DIVERGED_* (kvfpga_record.h),
                                   `index` the block, expected/got as it says */
  KVFPGA_E_RECORD_READ = 26,    /* a recording read from byte (got), outside what the recorder holds: from (expected)
                                   to (index); low 32 bits of each */
  KVFPGA_E_DRIVER = 27          /* format 4's drivers: port `index` has an enable and no entry (kind PORT); or entry
                                   `index` (kind DRIVER) names port (got), which has no enable or comes before the first
                                   one it may name (expected), or gives a tri-state output data (got) that is not the
                                   port's vector (expected; field DATA) */
} kvfpga_status;

/* Sections an error points into (kvfpga_error.kind). */
enum {
  KVFPGA_KIND_NONE = 0,
  KVFPGA_KIND_VECTOR = 1,
  KVFPGA_KIND_INSTRUCTION = 2,
  KVFPGA_KIND_REGISTER = 3,
  KVFPGA_KIND_MEMORY = 4,
  KVFPGA_KIND_WRITE_PORT = 5,
  KVFPGA_KIND_PORT = 6,
  KVFPGA_KIND_WATCH = 7,
  KVFPGA_KIND_PIN = 8,
  KVFPGA_KIND_BLOCK = 9,
  KVFPGA_KIND_PARAM = 10,
  KVFPGA_KIND_DRIVER = 11
};

/* Fields of an element an error points at (kvfpga_error.field). */
enum {
  KVFPGA_FIELD_NONE = 0,
  KVFPGA_FIELD_Y = 1,
  KVFPGA_FIELD_A = 2,
  KVFPGA_FIELD_B = 3,
  KVFPGA_FIELD_C = 4,
  KVFPGA_FIELD_D = 5,
  KVFPGA_FIELD_Q = 6,
  KVFPGA_FIELD_TRIGGER = 7, /* a flip-flop's clock, or a latch's enable */
  KVFPGA_FIELD_ARST = 8,
  KVFPGA_FIELD_ARST_VALUE = 9,
  KVFPGA_FIELD_MEMORY = 10,
  KVFPGA_FIELD_CLOCK = 11,
  KVFPGA_FIELD_EN = 12,
  KVFPGA_FIELD_ADDR = 13,
  KVFPGA_FIELD_DATA = 14,
  KVFPGA_FIELD_VECTOR = 15,
  KVFPGA_FIELD_PORT = 16,
  KVFPGA_FIELD_BIT = 17,
  KVFPGA_FIELD_IMAGE = 18,
  KVFPGA_FIELD_ARENA = 19,
  KVFPGA_FIELD_DIRECTION = 20,
  KVFPGA_FIELD_PARAM = 21,
  KVFPGA_FIELD_KIND = 22,
  KVFPGA_FIELD_TEXT = 23
};

/* A port's direction (kvfpga_signal_info.direction). 3 and 4 are a block's ports (format 2): the host writes what a
 * block drives into the design, as it writes an input, and reads what the design drives into a block. */
#define KVFPGA_DIR_INPUT 0u
#define KVFPGA_DIR_OUTPUT 1u
#define KVFPGA_DIR_WATCH 2u
#define KVFPGA_DIR_FROM_BLOCK 3u
#define KVFPGA_DIR_TO_BLOCK 4u
/* Format 4 (D-HW38): a port with an enable, per bit; a bit with enable 0 is released ('Z'). A tri-state output's vector
 * is its data; an inout's vector is its outside value (the pin's level), which the host writes, and the design reads
 * its pad, enable ? data : outside (instructions of the .kbit compute it). kvfpga_driver gives the data and enable. */
#define KVFPGA_DIR_TRISTATE 5u
#define KVFPGA_DIR_INOUT 6u

/* What failed: the status, which element (by its index in its section), which of its fields, the operation of an
 * instruction, and the expected and obtained values as each status explains. */
typedef struct kvfpga_error {
  int32_t code;
  uint32_t kind;
  uint32_t index;
  uint32_t field;
  uint32_t op;
  uint32_t expected;
  uint32_t got;
} kvfpga_error;

typedef struct kvfpga kvfpga;

/* A port or a watch: its vector, direction (KVFPGA_DIR_*), width and name. The name points into the
 * image (valid while the image lives) and is not NUL-terminated. */
typedef struct kvfpga_signal_info {
  uint32_t vector;
  uint32_t direction;
  uint32_t width;
  uint32_t name_len;
  const char* name;
} kvfpga_signal_info;

/* A board pin of a .kbit for a board (docs/KVFPGA.md «Pines»): the port and bit it carries, the board's GPIO, and its
 * flags (KVFPGA_PIN_*). The core checks the port and the bit; whether the board has that GPIO is the firmware's. */
typedef struct kvfpga_pin_info {
  uint32_t port;
  uint32_t bit;
  uint32_t gpio;
  uint32_t flags;
} kvfpga_pin_info;

#define KVFPGA_PIN_ACTIVE_LOW 1u
#define KVFPGA_PIN_PULL_UP 2u
#define KVFPGA_PIN_PULL_DOWN 4u
#define KVFPGA_PIN_INPUT 8u /* a block's pin parameter (format 2): the block reads it (UART rx); otherwise it drives it */

/* A block of the board (format 2): its type (the library's cell, e.g. "kmila_uart"), its instance name, its ports
 * (`port_count` consecutive ports from `first_port`, each KVFPGA_DIR_FROM_BLOCK or KVFPGA_DIR_TO_BLOCK, in the order the
 * compiler wrote them) and its parameters. Names point into the image and are not NUL-terminated. */
typedef struct kvfpga_block_info {
  uint32_t first_port;
  uint32_t port_count;
  uint32_t first_param;
  uint32_t param_count;
  uint32_t type_len;
  uint32_t name_len;
  const char* type;
  const char* name;
} kvfpga_block_info;

/* A block's parameter: a number (a generic), a text (a generic) or a board pin (from the map: the GPIO and its
 * KVFPGA_PIN_* flags). */
typedef struct kvfpga_param_info {
  uint32_t kind; /* KVFPGA_PARAM_* */
  uint32_t name_len;
  const char* name;
  int64_t value; /* NUMBER: the value; PIN: the GPIO */
  uint32_t flags; /* PIN: KVFPGA_PIN_* */
  uint32_t text_len;
  const char* text; /* TEXT */
} kvfpga_param_info;
#define KVFPGA_PARAM_NUMBER 0u
#define KVFPGA_PARAM_TEXT 1u
#define KVFPGA_PARAM_PIN 2u

/* The data and enable of a port with one (KVFPGA_DIR_TRISTATE or KVFPGA_DIR_INOUT): vectors of the port's width, to
 * read with kvfpga_read. */
typedef struct kvfpga_driver_info {
  uint32_t data;
  uint32_t enable;
} kvfpga_driver_info;

/* Checks the image and says how many arena bytes kvfpga_open() needs for it. */
KVFPGA_API int32_t kvfpga_measure(const uint8_t* image, uint32_t length, uint32_t* arena_bytes, kvfpga_error* error);

/* Checks the image (4-byte aligned), lays the design out in `arena` (8-byte aligned, kvfpga_measure() bytes) and
 * brings it to its initial state, settled without edges. The image must outlive the handle: the core reads its
 * sections in place. NULL on failure, with the cause in `error`. */
KVFPGA_API kvfpga* kvfpga_open(const uint8_t* image, uint32_t length, void* arena, uint32_t arena_bytes,
                               kvfpga_error* error);

/* Back to the initial state (power-up), settled without edges. Inputs go back to their initial values too. */
KVFPGA_API int32_t kvfpga_reset(kvfpga* f, kvfpga_error* error);

KVFPGA_API uint32_t kvfpga_port_count(const kvfpga* f);
KVFPGA_API int32_t kvfpga_port(const kvfpga* f, uint32_t index, kvfpga_signal_info* info);
KVFPGA_API uint32_t kvfpga_watch_count(const kvfpga* f);
KVFPGA_API int32_t kvfpga_watch(const kvfpga* f, uint32_t index, kvfpga_signal_info* info);
KVFPGA_API uint32_t kvfpga_pin_count(const kvfpga* f);
/* Pin `index` of the image (KVFPGA_E_OPERAND past the last). */
KVFPGA_API int32_t kvfpga_pin(const kvfpga* f, uint32_t index, kvfpga_pin_info* info);

KVFPGA_API uint32_t kvfpga_block_count(const kvfpga* f);
/* Block `index` (KVFPGA_E_OPERAND past the last). */
KVFPGA_API int32_t kvfpga_block(const kvfpga* f, uint32_t index, kvfpga_block_info* info);
KVFPGA_API uint32_t kvfpga_param_count(const kvfpga* f);
/* Parameter `index` of the image, counted over every block (KVFPGA_E_OPERAND past the last). */
KVFPGA_API int32_t kvfpga_param(const kvfpga* f, uint32_t index, kvfpga_param_info* info);
/* The data and enable of port `port` (format 4): KVFPGA_E_PORT past the last port, KVFPGA_E_DIRECTION for a port
 * without an enable. */
KVFPGA_API int32_t kvfpga_driver(const kvfpga* f, uint32_t port, kvfpga_driver_info* info);
/* Sets input port `port`, a port a block drives, or an inout's outside value (bit 0 in bit 0 of the first word; bits
 * above its width are ignored, missing words are 0). Takes effect at the next kvfpga_settle(). */
KVFPGA_API int32_t kvfpga_set_input(kvfpga* f, uint32_t port, const uint32_t* words, uint32_t word_count,
                                    kvfpga_error* error);

/* Evaluates until stable: combinational logic, asynchronous resets and latches, and every clock edge since the last
 * settle (docs/KVFPGA.md «Modelo de ejecución»). */
KVFPGA_API int32_t kvfpga_settle(kvfpga* f, kvfpga_error* error);

/* Like kvfpga_settle(), but no clock edge is taken: the inputs set since the last settle are values that did not
 * rise or fall (a clock that starts at 1 has not risen). For the inputs at power-up (a testbench's values at time 0, a
 * board's pins as they read when it starts) and for a bit that leaves an unknown value (U, X), at any time. */
KVFPGA_API int32_t kvfpga_power_up(kvfpga* f, kvfpga_error* error);

/* Copies vector `vector` (a port's, a watch's) into `words` (up to `word_count`); returns its width, 0 if it does not
 * exist. */
KVFPGA_API uint32_t kvfpga_read(const kvfpga* f, uint32_t vector, uint32_t* words, uint32_t word_count);

/* Flip-flop captures and memory writes since kvfpga_open() / kvfpga_reset(). */
KVFPGA_API uint64_t kvfpga_edges(const kvfpga* f);

/* CRC32 (IEEE 802.3, as zlib) of `length` bytes: the .kbit header's checksum, for whoever writes one. */
KVFPGA_API uint32_t kvfpga_crc32(const uint8_t* data, uint32_t length);
/* The CRC32 of what `crc` covers followed by `length` bytes: kvfpga_crc32_update(kvfpga_crc32(a), b) is the CRC32 of a
 * then b, and kvfpga_crc32_update(0, ...) is kvfpga_crc32 (zlib's crc32()). */
KVFPGA_API uint32_t kvfpga_crc32_update(uint32_t crc, const uint8_t* data, uint32_t length);

/* The error as a sentence in English (like the host's messages), NUL-terminated within `size`; returns the length it
 * needs (as snprintf). */
KVFPGA_API uint32_t kvfpga_describe(const kvfpga_error* error, char* text, uint32_t size);

#ifdef __cplusplus
}
#endif

#endif /* KVFPGA_H */
