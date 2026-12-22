// The FPGA on the board (revision 3, docs/PROTOCOLO.md «FPGA en la placa»; M-FPGA-placa): the .kbit kept in LittleFS on
// the factory «spiffs» partition (D-HW27), its load in chunks, its run in a task of its own on core 1, the autorun at
// power-up and the watches. Kmila does not take the board (D-HW29): the FPGA touches only the pins of its .kbit, and the
// end of a session, BYE or RESET leave it running; only FPGA_STOP and FPGA_ERASE stop it. The plain logic (load, run
// settings, pins, runner, status and watch bodies, autorun record) is lib/kmila_fpga, tested natively.
#include <LittleFS.h>
#include <driver/gpio.h>
#include <driver/gptimer.h>
#include <esp_heap_caps.h>
#include <freertos/FreeRTOS.h>
#include <freertos/semphr.h>
#include <freertos/task.h>

#include "bridge.h"
#include "kmila_clock.h"
#include "kmila_fpga.h"

namespace bridge {

namespace {

const char* const kDesignPath = "/design.kbit";
const char* const kLoadPath = "/design.tmp";
const char* const kAutorunPath = "/autorun";
// The FPGA task works this long, then leaves core 1 to the loop for a tick (the protocol and the Wi-Fi answer).
constexpr uint32_t kSliceUs = 4000;
constexpr UBaseType_t kTaskPriority = 2;  // above loopTask (1): the design runs at once and yields every slice
constexpr uint32_t kTaskStack = 4096;
constexpr BaseType_t kTaskCore = 1;
// LittleFS keeps blocks of its own (metadata) for a new file: what a .kbit may take is the free space less these.
constexpr uint32_t kFlashReserve = 2 * 4096;
// A recorded run (HW-E7, D-HW36): its stream waits in RAM until the PC reads it (FPGA_RECORD_READ), never in the flash
// (writing it pauses both cores). With BLE running about 45 KB stay free; the recording takes 16 KB of them.
#ifndef KMILA_RECORD_BUFFER
#define KMILA_RECORD_BUFFER 16384
#endif
constexpr uint32_t kRecordBuffer = KMILA_RECORD_BUFFER;
// Cycles between checks of the outputs' CRC in the recording: where a replay that differs is found, to this many.
constexpr uint32_t kRecordCheckEvery = 1024;

// The pads as the runner drives them: gpio_set_level, not digitalWrite, because the runner writes an output's level
// before pinMode turns its driver on (no glitch), and digitalWrite refuses a pin not yet set up as a GPIO.
struct Pads : PinIo {
  uint8_t read(uint8_t gpio) override { return uint8_t(gpio_get_level(gpio_num_t(gpio))); }
  void write(uint8_t gpio, uint8_t level) override { gpio_set_level(gpio_num_t(gpio), level); }
} pads;

bool mounted = false;

// The stored .kbit: its size and the CRC32 of the whole file (FPGA_LOAD_BEGIN's).
bool stored = false;
uint32_t stored_size = 0;
uint32_t stored_crc = 0;

bool autorun_set = false;
AutorunRecord autorun;

// The open design (in RAM): the image read from the flash, its arena, its pins, and its blocks' arena and pins.
uint32_t* image = nullptr;
void* arena = nullptr;
uint32_t arena_size = 0;
kvfpga* design = nullptr;
FpgaPin pins[kFpgaMaxPins];
size_t pin_count = 0;
void* block_arena = nullptr;
FpgaBlockPin block_pins[kFpgaMaxBlockPins];
size_t block_pin_count = 0;
// The recorder of the last run that asked for one; kept until the next run or until the design closes, so the PC
// reads the end of its stream after the run.
void* record_arena = nullptr;

FpgaLoader loader;
File load_file;

// What the FPGA task and the loop share, under design_lock: the runner (the design's state), the last run and the
// last problem. The task holds the lock for a slice at most, so the loop waits a few ms at worst.
SemaphoreHandle_t design_lock = nullptr;
FpgaRunner runner;  // its cycles are the last run's of the open design, 0 before one
FpgaRun last_run;
FpgaProblemRecord problem;

// The FPGA task lives from the first run on and waits for the next one between runs, so its handle stays valid for the
// timer and for stop_run (a task that deleted itself could be notified after it is gone).
TaskHandle_t task = nullptr;
SemaphoreHandle_t task_go = nullptr;    // given by start_run: a run begins
SemaphoreHandle_t task_exit = nullptr;  // given by the task when its run ends (its cycles, a core error, or a stop)
volatile bool stop_requested = false;
// Passes of the bridge's loop (fpga_loop counts them on loopTask); the timer mode reads them to leave the loop its turn.
volatile uint32_t loop_passes = 0;
bool running = false;  // the loop's view: a run started and not yet ended by fpga_loop or stop_run
// The design's clock in timer mode: a hardware timer (GPTimer) whose interrupt is on core 1, the FPGA's core. Not an
// esp_timer: its callbacks run in one task on core 0, shared with the Wi-Fi and mDNS, which held it up to 5 s while the
// board joined its network (20 restarts on the bench, 2026-12-21), and the design's clock stopped and then caught up.
gptimer_handle_t half_timer = nullptr;

struct Locked {
  Locked() { xSemaphoreTake(design_lock, portMAX_DELAY); }
  ~Locked() { xSemaphoreGive(design_lock); }
};

void publish(const FpgaProblemRecord& p) {
  Locked l;
  problem = p;
}

// The ACK of an FPGA order, and its problem as the board's last one when it failed (fpga_handle cleared the previous).
void finish(uint8_t seq, AckStatus status, const FpgaProblemRecord& p) {
  if (status != kOk) publish(p);
  ack(seq, status);
}

// The space for a .kbit, measured again only after the flash changed: measuring walks LittleFS's blocks, and every
// flash access pauses both cores, the FPGA's too (FPGA_STATUS is asked often, as a run is watched).
uint32_t space = 0;
bool space_known = false;

void flash_changed() { space_known = false; }

uint32_t flash_space() {
  if (!space_known) {
    const size_t total = LittleFS.totalBytes(), used = LittleFS.usedBytes();
    space = total > used + kFlashReserve ? uint32_t(total - used - kFlashReserve) : 0;
    space_known = true;
  }
  return space;
}

// A whole file read or written: how many bytes were (fewer when it is missing or the flash failed).
size_t read_file(const char* path, void* bytes, size_t size) {
  File file = LittleFS.open(path, "r");
  const size_t got = file ? file.read(static_cast<uint8_t*>(bytes), size) : 0;
  if (file) file.close();
  return got;
}

size_t write_file(const char* path, const void* bytes, size_t size) {
  File file = LittleFS.open(path, "w");
  const size_t put = file ? file.write(static_cast<const uint8_t*>(bytes), size) : 0;
  if (file) file.close();
  flash_changed();
  return put;
}

// True when `path` is not in the flash any more (or never was).
bool remove_file(const char* path) {
  const bool gone = !LittleFS.exists(path) || LittleFS.remove(path);
  flash_changed();
  return gone;
}

uint32_t largest_block() { return uint32_t(heap_caps_get_largest_free_block(MALLOC_CAP_8BIT)); }

// The last run's recorder, gone (its RAM freed).
void drop_recording() {
  {
    Locked l;
    runner.set_recording(nullptr, 0, 0, nullptr);
  }
  if (record_arena) heap_caps_free(record_arena);
  record_arena = nullptr;
}

void close_design() {
  drop_recording();
  design = nullptr;
  if (arena) heap_caps_free(arena);
  if (image) heap_caps_free(image);
  if (block_arena) heap_caps_free(block_arena);
  arena = nullptr;
  image = nullptr;
  block_arena = nullptr;
  arena_size = 0;
  pin_count = 0;
  block_pin_count = 0;
  Locked l;
  runner.set_blocks(nullptr, 0, nullptr);
  runner.clear();
  last_run = FpgaRun{};
}

// The .kbit at `path` into RAM (4-byte aligned, as the core reads it in place): kOk, or problem 7 (RAM) or 8 (flash).
AckStatus read_image(const char* path, uint32_t size, FpgaProblemRecord& p) {
  close_design();
  image = static_cast<uint32_t*>(heap_caps_malloc((size + 3) & ~3u, MALLOC_CAP_8BIT));
  if (!image) return p.set(kProblemRamFull, largest_block(), size);
  const size_t got = read_file(path, image, size);
  if (got != size) {
    close_design();
    return p.set(kProblemFlash, size, uint32_t(got));
  }
  return kOk;
}

// The image read opens with its arena, its pins and its blocks: kOk, or problem 5 (core), 7 (RAM), 10 (a pin) or 16
// (a block's pin).
AckStatus open_image(uint32_t size, FpgaProblemRecord& p) {
  const uint8_t* bytes = reinterpret_cast<const uint8_t*>(image);
  kvfpga_error e = {};
  uint32_t need = 0;
  if (kvfpga_measure(bytes, size, &need, &e) != KVFPGA_OK) return p.set_core(kProblemCore, e);
  arena = heap_caps_aligned_alloc(8, need, MALLOC_CAP_8BIT);
  if (!arena) return p.set(kProblemRamFull, largest_block(), size + need);
  arena_size = need;
  design = kvfpga_open(bytes, size, arena, need, &e);
  if (!design) return p.set_core(kProblemCore, e);
  AckStatus s = plan_pins(design, pin_allowed, pins, pin_count, p);
  if (s == kOk) s = plan_block_pins(design, pin_allowed, pins, pin_count, block_pins, block_pin_count, p);
  if (s != kOk || kvfpga_block_count(design) == 0) return s;
  // The blocks open here once, to check them against their types (problem 5, as the PC does); each run opens them
  // again at power-up (FpgaRunner::start).
  const uint32_t block_need = kvfpga_blocks_measure(design);
  block_arena = heap_caps_aligned_alloc(8, block_need, MALLOC_CAP_8BIT);
  if (!block_arena) return p.set(kProblemRamFull, largest_block(), size + need + block_need);
  if (!kvfpga_blocks_open(design, block_arena, block_need, &e)) return p.set_core(kProblemCore, e);
  Locked l;
  runner.set_blocks(block_arena, block_need, blocks_io());
  return kOk;
}

// The stored .kbit, open: kOk at once when it is, else read and opened (problem 9 when nothing is stored).
AckStatus open_stored(FpgaProblemRecord& p) {
  if (design) return kOk;
  if (!stored) return p.set(kProblemNothingStored);
  AckStatus s = read_image(kDesignPath, stored_size, p);
  if (s == kOk) s = open_image(stored_size, p);
  if (s != kOk) close_design();
  return s;
}

// The stored .kbit open and `run` checked against it (FPGA_RUN, FPGA_AUTORUN): kOk, or the status with its problem.
AckStatus open_for(const FpgaRun& run, FpgaProblemRecord& p) {
  const AckStatus s = open_stored(p);
  return s == kOk ? check_run(run, design, BoardClock::kMinMilliHz, BoardClock::kMaxMilliHz, p) : s;
}

void release_fpga_pins() { pin_owners().release_all_of(kOwnerFpga, release_pin_to_input); }

// The timer runs only while a run (and so the task) exists. True: the task woke and goes first when the interrupt ends.
bool IRAM_ATTR on_half_period(gptimer_handle_t, const gptimer_alarm_event_data_t*, void*) {
  BaseType_t woken = pdFALSE;
  vTaskNotifyGiveFromISR(task, &woken);
  return woken == pdTRUE;
}

// One run: edges as the mode says, the inputs between them, a slice at a time under the lock.
void run_design() {
  const FpgaRun run = last_run;  // written by start_run before it gave task_go
  ulTaskNotifyTake(pdTRUE, 0);   // notifications left from an earlier run (its last half periods, its stop)
  int32_t status = KVFPGA_OK;
  kvfpga_error e = {};
  bool high = false;
  uint32_t window_start = micros(), passes_seen = loop_passes;
  while (!stop_requested && status == KVFPGA_OK && !runner.done()) {
    if (run.mode == kFpgaTimer) {
      // The timer notifies each half period; with none in a tick, the inputs are read (an asynchronous reset acts).
      const uint32_t halves = ulTaskNotifyTake(pdTRUE, 1);
      uint32_t now;
      {
        Locked l;
        now = micros();  // the half periods that piled up are a few µs apart: one instant for the debounce
        if (halves == 0) status = runner.poll(pads, now, &e);
        for (uint32_t i = 0; i < halves && status == KVFPGA_OK && !runner.done() && !stop_requested; i++) {
          high = !high;
          status = runner.edge(high, pads, now, &e);
        }
      }
      // D-HW29: the bridge's loop keeps its turn, as in the other modes. A clock the design cannot keep (counter8's edge
      // measured 50-75 µs per wake here, against 9 µs back to back in the fastest mode) leaves the task no time blocked
      // but the interrupt's own, and loopTask, which serves the session on this core, would never run (from 4 kHz). A slice without one
      // pass of the loop rests the task a tick; the half periods that pile up meanwhile run when it wakes, so the
      // clock runs slower than asked, as the run's cycles show.
      if (now - window_start >= kSliceUs) {
        if (loop_passes == passes_seen) vTaskDelay(1);
        window_start = micros();
        passes_seen = loop_passes;
      }
      continue;
    }
    {
      Locked l;
      // One reading of the time per pass (micros() costs as much as a small design's edge): it stamps both edges'
      // inputs for the debounce (5 ms against a pass of µs) and ends the slice.
      const uint32_t t0 = micros();
      uint32_t now = t0;
      do {
        if (run.mode == kFpgaFastest) {
          status = runner.edge(true, pads, now, &e);
          if (status == KVFPGA_OK) status = runner.edge(false, pads, now, &e);
        } else {
          status = runner.poll(pads, now, &e);
        }
        now = micros();
      } while (status == KVFPGA_OK && !runner.done() && !stop_requested && now - t0 < kSliceUs);
    }
    vTaskDelay(1);
  }
  Locked l;
  runner.end_recording();  // its last check and its end, whatever ended the run
  if (status != KVFPGA_OK) problem.set_core(kProblemRunFailed, e);
}

void fpga_task(void*) {
  for (;;) {
    xSemaphoreTake(task_go, portMAX_DELAY);
    run_design();
    xSemaphoreGive(task_exit);
  }
}

// After the task's run ended: the timer stopped, the pins back to input. The design stays open (FPGA_WATCH reads its
// values).
void end_run() {
  if (half_timer) {
    const esp_err_t err = gptimer_stop(half_timer);
    if (err != ESP_OK && err != ESP_ERR_INVALID_STATE)
      DEBUG_LOG(2, "fpga: gptimer_stop failed (%s); the clock timer may still tick", esp_err_to_name(err));
  }
  blocks_stop();  // the drivers first: then their pins go back to input
  release_fpga_pins();
  running = false;
}

void stop_run() {
  if (!running) return;
  stop_requested = true;
  xTaskNotifyGive(task);  // a task waiting for the timer's next half period wakes at once
  // The task sees the request within an edge: a settle is bounded (KVFPGA_MAX_PASSES), so this wait ends.
  xSemaphoreTake(task_exit, portMAX_DELAY);
  end_run();
}

// FPGA_RUN (and the autorun): the stored .kbit open, the run checked, its pins taken, the design powered up on them and
// the task started; with `record`, the run recorded (revision 5). kOk, or the status with its problem (7, 9, 10, 11,
// 12, 14, 15, 17 or 18).
AckStatus start_run(const FpgaRun& run, bool record, FpgaProblemRecord& p) {
  const AckStatus s = open_for(run, p);
  if (s != kOk) return s;
  drop_recording();  // the last run's stream: a new run starts another, or none
  if (record) {
    const uint32_t need = kvfpga_recorder_measure(design, kRecordBuffer);
    record_arena = heap_caps_aligned_alloc(8, need, MALLOC_CAP_8BIT);
    if (!record_arena) return p.set(kProblemRamFull, largest_block(), need);
    const kvfpga_record_info info =
        board_record_info(stored_crc, run, kRecordCheckEvery, KMILA_FW_MAJOR, KMILA_FW_MINOR, KMILA_FW_PATCH);
    Locked l;
    runner.set_recording(record_arena, need, kRecordBuffer, &info);
  }
  if (run.mode == kFpgaTimer && !half_timer) return kNotSupported;
  PinOwners& owners = pin_owners();
  for (size_t i = 0; i < pin_count; i++)
    if (!owners.available(pins[i].gpio, kOwnerFpga)) return p.set(kProblemPinInUse, uint32_t(i), pins[i].gpio);
  for (size_t i = 0; i < block_pin_count; i++)
    if (!owners.available(block_pins[i].gpio, kOwnerFpga))
      return p.set(kProblemBlockPinInUse, block_pins[i].block, block_pins[i].gpio);
  for (size_t i = 0; i < pin_count; i++) {
    owners.claim(pins[i].gpio, kOwnerFpga);
    if (!pins[i].output()) set_input_mode(pins[i].gpio, pins[i].mode);
  }
  for (size_t i = 0; i < block_pin_count; i++) owners.claim(block_pins[i].gpio, kOwnerFpga);  // their drivers set them
  delayMicroseconds(50);  // let the pulls settle before the first read
  kvfpga_error e = {};
  int32_t started;
  {
    Locked l;
    // The outputs' levels go to their pads' registers here, before their drivers are on: no glitch.
    started = runner.start(design, pins, pin_count, run, pads, micros(), kInputDebounceUs, &e);
    last_run = run;
  }
  if (started != KVFPGA_OK) {
    release_fpga_pins();
    return p.set_core(kProblemRunFailed, e);
  }
  if (const AckStatus b = blocks_start(design, p); b != kOk) {
    release_fpga_pins();
    return b;
  }
  for (size_t i = 0; i < pin_count; i++)
    if (pins[i].output()) pinMode(pins[i].gpio, OUTPUT);  // Arduino's OUTPUT keeps the pad readable (input and output)
  if (!task && xTaskCreatePinnedToCore(fpga_task, "kmila-fpga", kTaskStack, nullptr, kTaskPriority, &task, kTaskCore) != pdPASS) {
    task = nullptr;
    blocks_stop();
    release_fpga_pins();
    return p.set(kProblemRamFull, largest_block(), kTaskStack);
  }
  stop_requested = false;
  running = true;
  xSemaphoreGive(task_go);
  if (run.mode == kFpgaTimer) {
    gptimer_alarm_config_t alarm = {};
    alarm.alarm_count = BoardClock::half_period_us(run.milli_hz);  // the timer counts microseconds
    alarm.reload_count = 0;
    alarm.flags.auto_reload_on_alarm = true;
    esp_err_t err = gptimer_set_raw_count(half_timer, 0);
    if (err == ESP_OK) err = gptimer_set_alarm_action(half_timer, &alarm);
    if (err == ESP_OK) err = gptimer_start(half_timer);
    if (err != ESP_OK) {
      stop_run();
      DEBUG_LOG(2, "fpga: the clock timer did not start (%s)", esp_err_to_name(err));
      return kNotSupported;
    }
  }
  return kOk;
}

// The stored .kbit replaced by the one just loaded (LittleFS renames over an existing file atomically).
bool replace_stored() {
  flash_changed();
  if (LittleFS.rename(kLoadPath, kDesignPath)) return true;
  return LittleFS.remove(kDesignPath) && LittleFS.rename(kLoadPath, kDesignPath);
}

void load_begin(const Frame& f) {
  if (f.body_len != 8) return ack(f.seq, kBadLength);
  if (running) return ack(f.seq, kFpgaRunning);
  if (load_file) load_file.close();
  FpgaProblemRecord p;
  const uint32_t size = get_u32(f.body);
  AckStatus s = loader.begin(size, get_u32(f.body + 4), flash_space(), p);
  if (s == kOk) {
    load_file = LittleFS.open(kLoadPath, "w");
    flash_changed();
    if (!load_file) {
      loader.cancel();
      s = p.set(kProblemFlash, size, 0);
    }
  }
  finish(f.seq, s, p);
}

void load_chunk(const Frame& f) {
  if (f.body_len <= kFpgaChunkHeader) return ack(f.seq, kBadLength);
  FpgaProblemRecord p;
  const uint32_t n = f.body_len - kFpgaChunkHeader;
  AckStatus s = loader.chunk(get_u32(f.body), n, p);
  if (s == kOk) {
    const size_t written = load_file.write(f.body + kFpgaChunkHeader, n);
    flash_changed();
    if (written != n) {
      loader.cancel();
      s = p.set(kProblemFlash, n, uint32_t(written));
    }
  }
  if (!loader.active() && load_file) load_file.close();
  finish(f.seq, s, p);
}

void load_end(const Frame& f) {
  if (f.body_len != 0) return ack(f.seq, kBadLength);
  if (load_file) load_file.close();
  FpgaProblemRecord p;
  AckStatus s = loader.end(p);
  if (s == kOk && running) s = kFpgaRunning;  // a run began during the load: the stored .kbit is in use
  if (s == kOk) {
    const uint32_t size = loader.size();
    s = read_image(kLoadPath, size, p);
    if (s == kOk) s = loader.check_crc(kvfpga_crc32(reinterpret_cast<const uint8_t*>(image), size), p);
    if (s == kOk) s = open_image(size, p);
    if (s == kOk && !replace_stored()) s = p.set(kProblemFlash, size, 0);
    if (s != kOk) close_design();
  }
  if (s == kOk) {
    stored = true;
    stored_size = loader.size();
    stored_crc = loader.crc();
    DEBUG_LOG(1, "fpga: %lu bytes stored (CRC32 %08lx), %u pins, arena %lu bytes", (unsigned long)stored_size,
              (unsigned long)stored_crc, unsigned(pin_count), (unsigned long)arena_size);
  } else if (!remove_file(kLoadPath)) {
    DEBUG_LOG(2, "fpga: the refused load's %s stays in the flash (it could not be removed); the next load replaces it", kLoadPath);
  }
  finish(f.seq, s, p);
}

void run_order(const Frame& f) {
  if (f.body_len != kFpgaRunBody && f.body_len != kFpgaRunRecordBody) return ack(f.seq, kBadLength);
  const bool record = f.body_len == kFpgaRunRecordBody && f.body[kFpgaRunBody] == 1;
  if (f.body_len == kFpgaRunRecordBody && f.body[kFpgaRunBody] > 1) return ack(f.seq, kBadArgument);
  if (running) return ack(f.seq, kFpgaRunning);
  FpgaProblemRecord p;
  const FpgaRun run = FpgaRun::read(f.body);
  const AckStatus s = start_run(run, record, p);
  if (s == kOk)
    DEBUG_LOG(1, "fpga: running in mode %u (clock port %u, %lu mHz, %lu cycles)%s", run.mode, run.clock_port,
              (unsigned long)run.milli_hz, (unsigned long)run.cycles, record ? ", recorded" : "");
  finish(f.seq, s, p);
}

void autorun_order(const Frame& f) {
  if (f.body_len < 1) return ack(f.seq, kBadLength);
  FpgaProblemRecord p;
  if (f.body[0] == 0) {
    if (f.body_len != 1) return ack(f.seq, kBadLength);
    if (!remove_file(kAutorunPath)) return finish(f.seq, p.set(kProblemFlash, AutorunRecord::kBytes, 0), p);
    autorun_set = false;
    return finish(f.seq, kOk, p);
  }
  if (f.body[0] != 1) return ack(f.seq, kBadArgument);
  if (f.body_len != 1 + kFpgaRunBody) return ack(f.seq, kBadLength);
  const FpgaRun run = FpgaRun::read(f.body + 1);
  const AckStatus s = open_for(run, p);
  if (s != kOk) return finish(f.seq, s, p);
  AutorunRecord record;
  record.crc = stored_crc;
  record.run = run;
  uint8_t bytes[AutorunRecord::kBytes];
  record.write(bytes);
  const size_t written = write_file(kAutorunPath, bytes, sizeof bytes);
  if (written != sizeof bytes) return finish(f.seq, p.set(kProblemFlash, AutorunRecord::kBytes, uint32_t(written)), p);
  autorun_set = true;
  autorun = record;
  finish(f.seq, kOk, p);
}

void erase_order(const Frame& f) {
  if (f.body_len != 0) return ack(f.seq, kBadLength);
  stop_run();
  close_design();
  if (load_file) load_file.close();
  loader.cancel();
  FpgaProblemRecord p;
  AckStatus s = kOk;
  for (const char* path : {kDesignPath, kAutorunPath, kLoadPath})
    if (!remove_file(path)) s = p.set(kProblemFlash);
  stored = autorun_set = false;
  stored_size = stored_crc = 0;
  DEBUG_LOG(1, "fpga: erased; the board is only the bridge");
  finish(f.seq, s, p);
}

void status_order(const Frame& f) {
  if (f.body_len != 0) return ack(f.seq, kBadLength);
  FpgaStatusInfo s;
  // A run that ended by itself is not running any more, though fpga_loop has not yet put its pins back.
  s.state = running && uxSemaphoreGetCount(task_exit) == 0 ? kFpgaStateRunning : stored ? kFpgaStateStopped : kFpgaStateEmpty;
  s.size = stored_size;
  s.crc = stored_crc;
  s.autorun = !autorun_set ? kAutorunOff : stored && autorun.crc == stored_crc ? kAutorunThis : kAutorunOther;
  if (design) {
    s.ports = uint16_t(kvfpga_port_count(design));
    s.watches = uint16_t(kvfpga_watch_count(design));
    s.arena = arena_size;
  }
  s.heap_free = uint32_t(heap_caps_get_free_size(MALLOC_CAP_8BIT));
  s.heap_block = largest_block();
  s.space = flash_space();
  {
    Locked l;
    s.cycles = runner.cycles();
    s.run = last_run;
    s.problem = problem;
  }
  uint8_t body[kFpgaStatusBody];
  write_status(s, body);
  send(kFpgaStatusReply, f.seq, body, kFpgaStatusBody);
}

void watch_order(const Frame& f) {
  if (!KMILA_VARIANT_DEBUG) return ack(f.seq, kNotSupported);
  if (!design) return ack(f.seq, kFpgaEmpty);
  FpgaProblemRecord p;
  uint8_t body[kMaxBody];
  size_t length = 0;
  AckStatus s;
  {
    Locked l;  // the values of one instant, between two cycles
    s = watch_reply(design, runner.cycles(), pins, pin_count, pads, f.body, f.body_len, body, length, p);
  }
  if (s != kOk) return finish(f.seq, s, p);
  send(kFpgaWatchReply, f.seq, body, uint8_t(length));
}

// FPGA_RECORD_READ (revision 5): the next bytes of the last run's recording, in debug and raw alike.
void record_read_order(const Frame& f) {
  if (f.body_len != kFpgaRecordReadBody) return ack(f.seq, kBadLength);
  const uint64_t from = uint64_t(get_u32(f.body)) | uint64_t(get_u32(f.body + 4)) << 32;
  uint8_t body[kMaxBody];
  size_t length = 0;
  kvfpga_error e = {};
  AckStatus s;
  {
    Locked l;  // the FPGA task writes the stream under the same lock
    s = record_reply(runner.recorder(), from, body, length, &e);
  }
  if (s != kOk) {
    char why[200];
    kvfpga_describe(&e, why, sizeof why);
    DEBUG_LOG(2, "fpga: FPGA_RECORD_READ refused: %s", why);
    return ack(f.seq, s);
  }
  send(kFpgaRecordReply, f.seq, body, uint8_t(length));
}

// At power-up: the stored .kbit's size and CRC32, its autorun record, and the run when the record is for it.
void restore() {
  if (!remove_file(kLoadPath))  // a load the power cut: the stored one stays
    DEBUG_LOG(2, "fpga: %s, a load cut by the power, could not be removed; the next load replaces it", kLoadPath);
  if (!LittleFS.exists(kDesignPath)) return;
  File file = LittleFS.open(kDesignPath, "r");
  stored_size = file ? uint32_t(file.size()) : 0;
  if (file) file.close();
  stored = true;
  FpgaProblemRecord p;
  if (read_image(kDesignPath, stored_size, p) != kOk) return publish(p);  // the CRC stays 0: the status says why
  stored_crc = kvfpga_crc32(reinterpret_cast<const uint8_t*>(image), stored_size);
  uint8_t bytes[AutorunRecord::kBytes + 1];  // one more: a longer file is not a record
  const size_t got = read_file(kAutorunPath, bytes, sizeof bytes);
  autorun_set = got > 0 && AutorunRecord::read(bytes, got, autorun);
  if (!autorun_set || autorun.crc != stored_crc) return close_design();  // no autorun for this .kbit: the RAM is free
  AckStatus s = open_image(stored_size, p);
  if (s == kOk) s = start_run(autorun.run, false, p);
  if (s != kOk) {
    close_design();
    publish(p);  // a failed autorun without a session: FPGA_STATUS tells the next PC that asks
  }
}

}  // namespace

void fpga_begin() {
  design_lock = xSemaphoreCreateMutex();
  task_go = xSemaphoreCreateBinary();
  task_exit = xSemaphoreCreateBinary();
  // Created here, in setup on core 1: its interrupt is allocated on the core that registers the callback. Any step that
  // fails leaves no timer: FPGA_RUN's timer mode is then NOT_SUPPORTED, and the other modes work.
  gptimer_config_t clock = {};
  clock.clk_src = GPTIMER_CLK_SRC_DEFAULT;
  clock.direction = GPTIMER_COUNT_UP;
  clock.resolution_hz = 1000000;
  gptimer_event_callbacks_t on_alarm = {};
  on_alarm.on_alarm = on_half_period;
  if (gptimer_new_timer(&clock, &half_timer) != ESP_OK) {
    half_timer = nullptr;
  } else if (gptimer_register_event_callbacks(half_timer, &on_alarm, nullptr) != ESP_OK || gptimer_enable(half_timer) != ESP_OK) {
    gptimer_del_timer(half_timer);
    half_timer = nullptr;
  }
  // The factory partition table's «spiffs» partition, formatted for LittleFS the first time (D-HW27).
  mounted = design_lock && task_go && task_exit && LittleFS.begin(true, "/littlefs", 4, "spiffs");
  if (mounted) restore();
}

void fpga_loop() {
  loop_passes = loop_passes + 1;
  if (!running || xSemaphoreTake(task_exit, 0) != pdTRUE) return;  // the run is still going
  end_run();
  DEBUG_LOG(1, "fpga: the run ended by itself after %lu cycles: its pins back to input", (unsigned long)runner.cycles());
}

bool fpga_available() { return mounted; }

bool fpga_running() { return running; }

void fpga_handle(const Frame& f) {
  if (!mounted) return ack(f.seq, kNotSupported);
  // The problem FPGA_STATUS reports is the last order's, or the run's that stopped by itself: a new order (but STATUS,
  // RECORD_READ, which only read, and STOP, which cannot fail) starts without one, so a refusal never shows an older
  // problem.
  if (f.type != kFpgaStatus && f.type != kFpgaStop && f.type != kFpgaRecordRead) publish(FpgaProblemRecord{});
  switch (f.type) {
    case kFpgaLoadBegin: return load_begin(f);
    case kFpgaLoad: return load_chunk(f);
    case kFpgaLoadEnd: return load_end(f);
    case kFpgaRun: return run_order(f);
    case kFpgaStop:
      if (f.body_len != 0) return ack(f.seq, kBadLength);
      stop_run();
      DEBUG_LOG(1, "fpga: stopped; its pins back to input");
      return ack(f.seq, kOk);
    case kFpgaStatus: return status_order(f);
    case kFpgaAutorun: return autorun_order(f);
    case kFpgaErase: return erase_order(f);
    case kFpgaWatch: return watch_order(f);
    case kFpgaRecordRead: return record_read_order(f);
    default: return ack(f.seq, kUnknownType);
  }
}

}  // namespace bridge
