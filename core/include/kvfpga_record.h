/* Recording a run and replaying it the same (HW-E7, docs/GRABACION.md, D-HW35–D-HW37): what enters the design — the
 * input ports a host sets and what the blocks' transport answers (kvfpga_block_io) — is written as a stream of records,
 * and kvfpga_replay() runs the same design from that stream alone, on the board's core or the PC's, to the same state.
 * Written once for the board and the PC; no dynamic memory: the caller gives the arenas.
 *
 * A host that records calls, around each core call it makes:
 *   - kvfpga_recorder_input() after it sets an input port (not the clock: the replay drives it) or an inout's outside
 *     value (format 4);
 *   - kvfpga_recorder_step() before it powers up, takes a clock edge or settles an input change, and
 *     kvfpga_recorder_settled() after it;
 *   - kvfpga_blocks_edge() with kvfpga_recorder_io() in place of its own io;
 *   - kvfpga_recorder_end() when the run ends.
 * The replay drives the core the way FpgaRunner (firmware/lib/kmila_fpga) and kmila-board's `fpga sim` do: kvfpga_reset,
 * the blocks opened, the clock (if any) set to 0, then each record in order; a rising edge with blocks is
 * kvfpga_blocks_edge, any other edge sets the clock and settles.
 *
 * To check that the replay is the run: after each step both sides fold the changes of the design's output ports, of
 * the ports it drives into blocks and of the data and the enable of each port with one (format 4) into a CRC32, with
 * the cycle; the recording carries that CRC every `check_every`
 * cycles and at its end, and the replay compares. Each packet the design sends is compared by its CRC32 too. */
#ifndef KVFPGA_RECORD_H
#define KVFPGA_RECORD_H

#include "kvfpga_blocks.h"

#ifdef __cplusplus
extern "C" {
#endif

/* The stream's version (in its first record). */
#define KVFPGA_RECORD_VERSION 1u

/* Steps (kvfpga_recorder_step, kvfpga_replay_step_fn). */
#define KVFPGA_STEP_POWER_UP 1u /* kvfpga_power_up */
#define KVFPGA_STEP_RISE 2u     /* the clock to 1: kvfpga_blocks_edge with blocks, else set and settle */
#define KVFPGA_STEP_FALL 3u     /* the clock to 0, settled */
#define KVFPGA_STEP_SETTLE 4u   /* an input changed between edges (or in a run without a clock), settled */

/* A recorder's state (kvfpga_recorder_state). */
#define KVFPGA_RECORDING 1u /* still recording */
#define KVFPGA_RECORD_ENDED 2u /* kvfpga_recorder_end() wrote its end */
#define KVFPGA_RECORD_FULL 3u  /* its buffer filled: it holds whole the cycles up to one, nothing after; the run goes on */

/* How a recording ended (kvfpga_replay_report.end). */
#define KVFPGA_REPLAY_ENDED 1u /* the run ended: everything was replayed */
#define KVFPGA_REPLAY_FULL 2u  /* the recording filled at cycle `recorded`: replayed up to its last record */
#define KVFPGA_REPLAY_CUT 3u   /* the stream stops without an end (the transfer was cut): replayed up to there */

/* What the replay found different from the recording (kvfpga_error.op with KVFPGA_E_DIVERGED). */
#define KVFPGA_DIVERGED_OUTPUTS 1u   /* the outputs' CRC at a check: expected, got */
#define KVFPGA_DIVERGED_SEND 2u      /* block `index` sent a packet the recording has not (got: its CRC32) */
#define KVFPGA_DIVERGED_PACKET 3u    /* block `index` sent another packet: CRC32 expected, got */
#define KVFPGA_DIVERGED_RETRY 4u     /* block `index` offered a new packet where the recording retries one (got 1), or
                                        the other way round (got 0) */
#define KVFPGA_DIVERGED_UNASKED 5u   /* the recording answers block `index` (expected: the record) where the design did
                                        not ask */
#define KVFPGA_DIVERGED_RECEIVE 6u   /* block `index` takes at most expected bytes; the recording gives got */

/* The first record: what the recording was made with. `host`: bytes the host keeps there (the board: FPGA_RUN's 10
 * bytes and its firmware version, docs/GRABACION.md). */
typedef struct kvfpga_record_info {
  uint32_t kbit_crc;    /* the .kbit's CRC32, as kvfpga_crc32 of the whole file */
  uint32_t clock_port;  /* the port of the design's clock; KVFPGA_NO_CLOCK in a run without one */
  uint32_t check_every; /* cycles between checks of the outputs' CRC; 0: only at the end */
  uint32_t host_length; /* bytes of host used, at most 16 */
  uint8_t host[16];
} kvfpga_record_info;
#define KVFPGA_NO_CLOCK 0xFFFFFFFFu

typedef struct kvfpga_recorder kvfpga_recorder;

/* Bytes of arena (8-byte aligned) a recorder of `f` with a buffer of `buffer_bytes` needs. A buffer smaller than the
 * first record, the longest packet and the end together (about 630 bytes) is taken as that size. */
KVFPGA_API uint32_t kvfpga_recorder_measure(const kvfpga* f, uint32_t buffer_bytes);

/* A recorder of `f` (opened, with its blocks if it has any), its first record written. NULL on failure (arena or
 * buffer too small, alignment), with the cause in `error`. */
KVFPGA_API kvfpga_recorder* kvfpga_recorder_open(const kvfpga* f, void* arena, uint32_t arena_bytes, uint32_t buffer_bytes,
                                                 const kvfpga_record_info* info, kvfpga_error* error);

KVFPGA_API void kvfpga_recorder_input(kvfpga_recorder* r, uint32_t port, const uint32_t* words, uint32_t word_count);
KVFPGA_API void kvfpga_recorder_step(kvfpga_recorder* r, uint32_t step);
KVFPGA_API void kvfpga_recorder_settled(kvfpga_recorder* r);

/* An io that calls `inner` (which may be NULL, or have NULL functions, as kvfpga_blocks_edge takes them) and records
 * its answers. Valid while the recorder lives; `inner` is copied. */
KVFPGA_API const kvfpga_block_io* kvfpga_recorder_io(kvfpga_recorder* r, const kvfpga_block_io* inner);

/* The run ended at its last step: the last check and the end are written. */
KVFPGA_API void kvfpga_recorder_end(kvfpga_recorder* r);

/* The stream from byte `from` (counted from the recording's first byte, as the reader received it): the bytes before it
 * are released, and up to `capacity` bytes from it go to `out` (*length) and stay held until a later read releases them,
 * so a reader that loses them reads again from the same byte (docs/GRABACION.md). KVFPGA_OK, or KVFPGA_E_RECORD_READ
 * when `from` is before what was released or past what was written. */
KVFPGA_API int32_t kvfpga_recorder_read(kvfpga_recorder* r, uint64_t from, uint8_t* out, uint32_t capacity, uint32_t* length,
                                        kvfpga_error* error);
/* Bytes written and not yet released (those a read from the last byte released gives). */
KVFPGA_API uint32_t kvfpga_recorder_pending(const kvfpga_recorder* r);
/* KVFPGA_RECORDING, KVFPGA_RECORD_ENDED or KVFPGA_RECORD_FULL; `cycles`: the cycles recorded (full: the last one it holds whole). */
KVFPGA_API uint32_t kvfpga_recorder_state(const kvfpga_recorder* r, uint64_t* cycles);

/* What a replay did. */
typedef struct kvfpga_replay_report {
  uint64_t cycles;    /* rising edges replayed */
  uint64_t recorded;  /* ENDED: the run's cycles; FULL: the last cycle the recording holds whole; CUT: 0 */
  uint64_t checked;   /* the last cycle whose outputs' CRC matched the recording's (0: none yet) */
  uint32_t checks;    /* checks that matched */
  uint32_t end;       /* KVFPGA_REPLAY_*; 0 when the replay stopped on an error */
  uint32_t used;      /* bytes of the stream replayed (CUT: where the last whole record ends) */
  kvfpga_record_info info; /* the recording's first record */
} kvfpga_replay_report;

/* The first record of `stream`: what the recording was made with (before replaying it: its clock, its host bytes).
 * KVFPGA_OK, or KVFPGA_E_RECORD / KVFPGA_E_RECORD_VERSION as kvfpga_replay would say. */
KVFPGA_API int32_t kvfpga_record_info_of(const uint8_t* stream, uint32_t length, kvfpga_record_info* info, kvfpga_error* error);

/* Called after each step of the replay, with the cycles so far (a VCD, a progress). */
typedef void (*kvfpga_replay_step_fn)(void* user, uint64_t cycles, uint32_t step);

/* Bytes of arena (8-byte aligned) kvfpga_replay needs for `f`. */
KVFPGA_API uint32_t kvfpga_replay_measure(const kvfpga* f);

/* Replays `stream` on `f` from its power-up (it resets `f`). `kbit_crc`: the CRC32 of the .kbit `f` was opened from;
 * a recording made with another is refused (KVFPGA_E_RECORD_KBIT). KVFPGA_OK when every check and packet matched up
 * to the end the report gives; KVFPGA_E_DIVERGED with what differs (the cycle is the report's `cycles`); a core error
 * as the core gives it. `step`: may be NULL. */
KVFPGA_API int32_t kvfpga_replay(kvfpga* f, void* arena, uint32_t arena_bytes, uint32_t kbit_crc, const uint8_t* stream,
                                 uint32_t length, kvfpga_replay_step_fn step, void* user, kvfpga_replay_report* report,
                                 kvfpga_error* error);

#ifdef __cplusplus
}
#endif

#endif /* KVFPGA_RECORD_H */
