/* kvfpga: the virtual FPGA core of KmilaHardware (HW-E4; docs/KVFPGA.md). It runs a «Kmila bitstream» (.kbit,
 * format 1): a synthesized design as word-level cells, evaluated as an FPGA would run it.
 *
 * One implementation for every place it runs: Kmila's native library (P/Invoke, M-FPGA-Kmila), the ESP32 firmware
 * (M-FPGA-placa) and, later, Wasm. No dynamic memory and no dependencies: the caller gives the arena, sized by
 * kvfpga_measure(). Every failure comes back as a kvfpga_error that kvfpga_describe() turns into a sentence saying
 * what, where and why (rule 25). */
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
/* Passes of one settle before it is an oscillation (docs/KVFPGA.md «Modelo de ejecución»). */
#define KVFPGA_MAX_PASSES 64u

typedef enum kvfpga_status {
  KVFPGA_OK = 0,
  KVFPGA_E_SHORT = 1,       /* fewer bytes than the header or than the header says (got = bytes, expected = needed) */
  KVFPGA_E_MAGIC = 2,       /* not a .kbit */
  KVFPGA_E_VERSION = 3,     /* format version (got) this core does not run (expected) */
  KVFPGA_E_CRC = 4,         /* CRC32 of the payload (got) is not the header's (expected) */
  KVFPGA_E_LAYOUT = 5,      /* the sections do not add up to the length (got = their end, expected = length) */
  KVFPGA_E_VECTOR = 6,      /* vector `index` lies outside the state or has width 0 (got = its end word) */
  KVFPGA_E_OPERAND = 7,     /* element `index` names a vector that does not exist (got) or of the wrong width */
  KVFPGA_E_OPCODE = 8,      /* instruction `index` has an unknown operation (got) */
  KVFPGA_E_ARENA = 9,       /* the arena is too small (got = bytes given, expected = bytes needed) or misaligned */
  KVFPGA_E_PORT = 10,       /* port `index` does not exist (got = port count) or is not an input / output */
  KVFPGA_E_OSCILLATION = 11,/* the design did not settle in KVFPGA_MAX_PASSES passes; index = last element that changed */
  KVFPGA_E_MEMORY = 12,     /* memory `index` or its write port lies outside the memory area */
  KVFPGA_E_BITFIELD = 13,   /* COPY `index` reaches past its vectors (got = end bit, expected = width) */
  KVFPGA_E_NAME = 14,       /* port or watch `index` has a name outside the names section */
} kvfpga_status;

/* What failed: the status, which element (instruction, vector, port… by its index in its section, or a byte offset)
 * and the expected and obtained values when they apply. `kind` names the section of `index` (KVFPGA_KIND_*). */
typedef struct kvfpga_error {
  int32_t code;
  uint32_t kind;
  uint32_t index;
  uint32_t expected;
  uint32_t got;
} kvfpga_error;

enum {
  KVFPGA_KIND_NONE = 0,
  KVFPGA_KIND_VECTOR = 1,
  KVFPGA_KIND_INSTRUCTION = 2,
  KVFPGA_KIND_FLIPFLOP = 3,
  KVFPGA_KIND_LATCH = 4,
  KVFPGA_KIND_MEMORY = 5,
  KVFPGA_KIND_WRITE_PORT = 6,
  KVFPGA_KIND_PORT = 7,
  KVFPGA_KIND_WATCH = 8,
  KVFPGA_KIND_PIN = 9,
};

typedef struct kvfpga kvfpga;

typedef struct kvfpga_port_info {
  uint32_t vector;
  uint32_t direction; /* 0 input, 1 output */
  uint32_t width;
  const char* name;   /* inside the image: valid while the image lives; not NUL-terminated */
  uint32_t name_len;
} kvfpga_port_info;

/* Checks the image and says how many arena bytes kvfpga_open() needs for it. */
KVFPGA_API int32_t kvfpga_measure(const uint8_t* image, uint32_t length, uint32_t* arena_bytes, kvfpga_error* error);

/* Checks the image, lays the design out in `arena` (8-byte aligned, kvfpga_measure() bytes) and brings it to its
 * initial state, settled without edges. The image must outlive the handle (names point into it). NULL on failure. */
KVFPGA_API kvfpga* kvfpga_open(const uint8_t* image, uint32_t length, void* arena, uint32_t arena_bytes, kvfpga_error* error);

/* Back to the initial state (power-up), settled without edges. */
KVFPGA_API void kvfpga_reset(kvfpga* f);

KVFPGA_API uint32_t kvfpga_port_count(const kvfpga* f);
KVFPGA_API int32_t kvfpga_port(const kvfpga* f, uint32_t index, kvfpga_port_info* info);

/* Sets input port `port` (words: bit 0 in bit 0 of the first word; bits above its width are ignored). Takes effect at
 * the next kvfpga_settle(). */
KVFPGA_API int32_t kvfpga_set_input(kvfpga* f, uint32_t port, const uint32_t* words, uint32_t word_count, kvfpga_error* error);

/* Evaluates until stable: combinational logic, asynchronous resets and latches, and every clock edge since the last
 * settle (docs/KVFPGA.md «Modelo de ejecución»). */
KVFPGA_API int32_t kvfpga_settle(kvfpga* f, kvfpga_error* error);

/* Copies vector `vector` (a port's, a watch's) into `words`; returns its width, or 0 when it does not exist. */
KVFPGA_API uint32_t kvfpga_read(const kvfpga* f, uint32_t vector, uint32_t* words, uint32_t word_count);

/* Clock edges taken since kvfpga_open() / kvfpga_reset() (every flip-flop that captured counts once per settle pass). */
KVFPGA_API uint64_t kvfpga_edges(const kvfpga* f);

/* The error as a sentence (English, like the host's messages), NUL-terminated within `size`; returns its length. */
KVFPGA_API uint32_t kvfpga_describe(const kvfpga_error* error, char* text, uint32_t size);

#ifdef __cplusplus
}
#endif

#endif /* KVFPGA_H */
