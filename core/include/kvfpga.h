/* kvfpga: the virtual FPGA core of KmilaHardware (HW-E4; docs/KVFPGA.md). It runs a «Kmila bitstream» (.kbit,
 * format 1): a synthesized design as word-level cells, evaluated as an FPGA would run it.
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

#define KVFPGA_FORMAT_VERSION 1u
#define KVFPGA_HEADER_BYTES 64u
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
  KVFPGA_E_DIRECTION = 17,   /* port `index` is an output: only inputs take values */
  KVFPGA_E_OSCILLATION = 18  /* the design did not settle in (expected) passes; `kind` `index` changed last */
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
  KVFPGA_KIND_PIN = 8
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
  KVFPGA_FIELD_DIRECTION = 20
};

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

/* A port or a watch: its vector, direction (0 input, 1 output, 2 watch), width and name. The name points into the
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

/* Sets input port `port` (bit 0 in bit 0 of the first word; bits above its width are ignored, missing words are 0).
 * Takes effect at the next kvfpga_settle(). */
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

/* The error as a sentence in English (like the host's messages), NUL-terminated within `size`; returns the length it
 * needs (as snprintf). */
KVFPGA_API uint32_t kvfpga_describe(const kvfpga_error* error, char* text, uint32_t size);

#ifdef __cplusplus
}
#endif

#endif /* KVFPGA_H */
