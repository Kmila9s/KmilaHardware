// The board's blocks around the virtual FPGA (kvfpga_blocks.h, docs/BLOQUES.md): the type table and the edge logic,
// once for the board and the PC. No dynamic memory, no exceptions; C++11 like the core.
#include "kvfpga_blocks.h"

#include <string.h>

namespace {

// ---- The types (host/Kmila.Hardware.Boards/HardBlocks.cs says the same: FpgaBlockTests compares) ----

const kvfpga_block_port_info kPwm[] = {{"duty", 1, 0, "RES_BITS"}, {"enable", 1, 1, nullptr}};

const kvfpga_block_port_info kUart[] = {{"tx_data", 1, 8, nullptr},  {"tx_valid", 1, 1, nullptr}, {"tx_ready", 0, 1, nullptr},
                                        {"rx_data", 0, 8, nullptr},  {"rx_valid", 0, 1, nullptr}, {"rx_ready", 1, 1, nullptr},
                                        {"rx_overrun", 0, 1, nullptr}};

const kvfpga_block_port_info kUdp[] = {{"tx_data", 1, 8, nullptr}, {"tx_last", 1, 1, nullptr}, {"tx_valid", 1, 1, nullptr},
                                       {"tx_ready", 0, 1, nullptr}, {"rx_data", 0, 8, nullptr}, {"rx_last", 0, 1, nullptr},
                                       {"rx_valid", 0, 1, nullptr}, {"rx_ready", 1, 1, nullptr}, {"link_up", 0, 1, nullptr}};

const kvfpga_block_port_info kEspNow[] = {
    {"tx_dest", 1, 48, nullptr}, {"tx_data", 1, 8, nullptr}, {"tx_last", 1, 1, nullptr}, {"tx_valid", 1, 1, nullptr},
    {"tx_ready", 0, 1, nullptr}, {"tx_done", 0, 1, nullptr}, {"tx_ok", 0, 1, nullptr},   {"rx_src", 0, 48, nullptr},
    {"rx_data", 0, 8, nullptr},  {"rx_last", 0, 1, nullptr}, {"rx_valid", 0, 1, nullptr}, {"rx_ready", 1, 1, nullptr}};

const kvfpga_block_port_info kBle[] = {{"connected", 0, 1, nullptr}, {"rx_data", 0, 8, nullptr}, {"rx_last", 0, 1, nullptr},
                                       {"rx_valid", 0, 1, nullptr},  {"rx_ready", 1, 1, nullptr}, {"tx_data", 1, 8, nullptr},
                                       {"tx_last", 1, 1, nullptr},   {"tx_valid", 1, 1, nullptr}, {"tx_ready", 0, 1, nullptr}};

#define KV_COUNT(a) (uint32_t)(sizeof a / sizeof *a)

// Packets: an ESP-NOW frame carries 250 bytes; a BLE notification, 244 (an MTU of 247); a UDP datagram is kept to 512
// so the board's RAM holds a few of them. The UART's bytes come in chunks of up to 64.
const kvfpga_block_type_info kTypes[] = {
    {"kmila_pwm", KV_COUNT(kPwm), kPwm, 0},           {"kmila_uart", KV_COUNT(kUart), kUart, 64},
    {"kmila_udp", KV_COUNT(kUdp), kUdp, KVFPGA_BLOCK_MAX_PACKET},         {"kmila_espnow", KV_COUNT(kEspNow), kEspNow, 250},
    {"kmila_ble", KV_COUNT(kBle), kBle, 244},
};

// What a port does, by its name: the same logic serves every type that has it.
enum Role {
  kDuty, kEnable, kTxData, kTxLast, kTxValid, kTxReady, kTxDest, kTxDone, kTxOk,
  kRxData, kRxLast, kRxValid, kRxReady, kRxSrc, kRxOverrun, kLink, kRoles
};
const char* const kRoleNames[kRoles] = {"duty",    "enable",  "tx_data", "tx_last",  "tx_valid", "tx_ready",
                                        "tx_dest", "tx_done", "tx_ok",   "rx_data",  "rx_last",  "rx_valid",
                                        "rx_ready", "rx_src", "rx_overrun", nullptr};
const uint32_t kNone = 0xFFFFFFFFu;

struct Block {
  uint32_t index;                 // in the .kbit
  const kvfpga_block_type_info* type;
  uint32_t port[kRoles];          // the .kbit's port for each role the type has, else kNone
  uint32_t vector[kRoles];
  bool to_block[kRoles];          // the design drives it: sampled; else the block drives it: written
  uint32_t in[kRoles][2];         // sampled before the edge (up to 48 bits)
  uint32_t out[kRoles][2];        // what the block drives now
  uint8_t* tx;                    // the packet the design is writing
  uint8_t* rx;                    // the packet it is reading
  uint32_t tx_len, rx_len, rx_at;
  bool tx_pending, tx_too_long, pwm_known;
  uint8_t dest[6], src[6];
  uint32_t pwm_duty, pwm_enable;
};

}  // namespace

struct kvfpga_blocks {
  kvfpga* f;
  uint32_t count;
  Block* blocks;
};

namespace {

uint32_t align8(uint32_t n) { return (n + 7u) & ~7u; }

const kvfpga_block_type_info* find_type(const char* name, uint32_t len, uint32_t* index) {
  for (uint32_t i = 0; i < KV_COUNT(kTypes); i++)
    if (strlen(kTypes[i].name) == len && memcmp(kTypes[i].name, name, len) == 0) {
      *index = i;
      return &kTypes[i];
    }
  return nullptr;
}

Role role_of(const char* name) {
  // The UDP's link_up and the BLE's connected are one role: the transport's LINK state.
  if (strcmp(name, "link_up") == 0 || strcmp(name, "connected") == 0) return kLink;
  for (int r = 0; r < kLink; r++)
    if (strcmp(kRoleNames[r], name) == 0) return Role(r);
  return kRoles;
}

int32_t fail(kvfpga_error* e, int32_t code, uint32_t block, uint32_t field, uint32_t expected, uint32_t got, uint32_t type) {
  if (e) {
    e->code = code;
    e->kind = KVFPGA_KIND_BLOCK;
    e->index = block;
    e->field = field;
    e->op = type;
    e->expected = expected;
    e->got = got;
  }
  return code;
}

// Checks block `i` of `f` against its type and fills `b` (its buffers come after the blocks, at `buffers`).
int32_t bind(kvfpga* f, uint32_t i, Block* b, uint8_t*& buffers, kvfpga_error* e) {
  kvfpga_block_info info;
  kvfpga_block(f, i, &info);
  uint32_t t = 0;
  const kvfpga_block_type_info* type = find_type(info.type, info.type_len, &t);
  if (!type) return fail(e, KVFPGA_E_BLOCK_TYPE, i, KVFPGA_FIELD_NONE, 0, 0, 0);
  if (info.port_count != type->port_count)
    return fail(e, KVFPGA_E_BLOCK_SHAPE, i, KVFPGA_FIELD_NONE, type->port_count, info.port_count, t);
  memset(b, 0, sizeof *b);
  b->index = i;
  b->type = type;
  for (int r = 0; r < kRoles; r++) b->port[r] = b->vector[r] = kNone;
  for (uint32_t k = 0; k < type->port_count; k++) {
    const kvfpga_block_port_info& want = type->ports[k];
    kvfpga_signal_info s;
    kvfpga_port(f, info.first_port + k, &s);
    // A block port is named instance.port: what follows the last dot must be the type's port.
    const char* dot = static_cast<const char*>(memchr(s.name, '.', s.name_len));
    const char* own = s.name;
    uint32_t own_len = s.name_len;
    for (const char* d = dot; d; d = static_cast<const char*>(memchr(d + 1, '.', s.name + s.name_len - d - 1))) {
      own = d + 1;
      own_len = (uint32_t)(s.name + s.name_len - own);
    }
    if (own_len != strlen(want.name) || memcmp(own, want.name, own_len) != 0)
      return fail(e, KVFPGA_E_BLOCK_SHAPE, i, KVFPGA_FIELD_PORT, k, k, t);
    if (s.direction != (want.to_block ? KVFPGA_DIR_TO_BLOCK : KVFPGA_DIR_FROM_BLOCK))
      return fail(e, KVFPGA_E_BLOCK_SHAPE, i, KVFPGA_FIELD_DIRECTION, k, k, t);
    if ((want.width != 0 && s.width != want.width) || s.width > 64)
      return fail(e, KVFPGA_E_BLOCK_SHAPE, i, KVFPGA_FIELD_VECTOR, want.width ? want.width : 64, s.width, t);
    Role r = role_of(want.name);
    b->port[r] = info.first_port + k;
    b->vector[r] = s.vector;
    b->to_block[r] = want.to_block != 0;
  }
  b->tx = buffers;
  b->rx = buffers + type->max_packet;
  buffers += align8(2 * type->max_packet);
  return KVFPGA_OK;
}

uint64_t value(const uint32_t (&w)[2]) { return (uint64_t)w[0] | (uint64_t)w[1] << 32; }

void set(Block* b, Role r, uint64_t v) {
  b->out[r][0] = (uint32_t)v;
  b->out[r][1] = (uint32_t)(v >> 32);
}

int32_t write_outputs(kvfpga* f, Block* b, kvfpga_error* e) {
  for (int r = 0; r < kRoles; r++)
    if (b->port[r] != kNone && !b->to_block[r])
      if (int32_t status = kvfpga_set_input(f, b->port[r], b->out[r], 2, e)) return status;
  return KVFPGA_OK;
}

bool has(const Block* b, Role r) { return b->port[r] != kNone; }

bool in(const Block* b, Role r) { return has(b, r) && (b->in[r][0] & 1u); }

void mac(uint8_t (&to)[6], uint64_t v) {
  for (int i = 0; i < 6; i++) to[i] = (uint8_t)(v >> (40 - 8 * i));  // tx_dest[47:40] is the MAC's first byte
}

uint64_t mac_value(const uint8_t (&m)[6]) {
  uint64_t v = 0;
  for (int i = 0; i < 6; i++) v = v << 8 | m[i];
  return v;
}

// The design → block stream: a byte passes when tx_valid (sampled) and tx_ready (what the block drove) are both 1.
// Returns the TX_DONE/TX_OK events of a packet dropped here (too long).
uint32_t transmit(Block* b, const kvfpga_block_io* io) {
  uint32_t events = 0;
  const bool packets = has(b, kTxLast);
  const uint8_t* dest = has(b, kTxDest) ? b->dest : nullptr;
  if (b->tx_pending) {
    if (!io->send || io->send(io->user, b->index, b->tx, b->tx_len, dest)) b->tx_pending = false, b->tx_len = 0;
  } else if (in(b, kTxValid) && (b->out[kTxReady][0] & 1u)) {
    const uint8_t byte = (uint8_t)b->in[kTxData][0];
    if (!packets) {
      b->tx[0] = byte;
      b->tx_len = 1;
      b->tx_pending = io->send && !io->send(io->user, b->index, b->tx, 1, nullptr);
      if (!b->tx_pending) b->tx_len = 0;
    } else {
      if (b->tx_len == 0 && dest) mac(b->dest, value(b->in[kTxDest]));
      if (b->tx_len < b->type->max_packet)
        b->tx[b->tx_len++] = byte;
      else
        b->tx_too_long = true;
      if (in(b, kTxLast)) {
        if (b->tx_too_long) {
          // Longer than the block carries: dropped whole; ESP-NOW reports it as a send that failed.
          b->tx_len = 0;
          b->tx_too_long = false;
          events = KVFPGA_IO_TX_DONE;
        } else {
          b->tx_pending = io->send && !io->send(io->user, b->index, b->tx, b->tx_len, dest);
          if (!b->tx_pending) b->tx_len = 0;
        }
      }
    }
  }
  if (has(b, kTxReady)) set(b, kTxReady, b->tx_pending ? 0 : 1);
  return events;
}

// The block → design stream: the byte shown passes when rx_valid (driven) and rx_ready (sampled) are both 1.
void receive(Block* b, const kvfpga_block_io* io) {
  if ((b->out[kRxValid][0] & 1u) && in(b, kRxReady) && ++b->rx_at >= b->rx_len) b->rx_len = b->rx_at = 0;
  if (b->rx_len == 0 && io->receive) {
    memset(b->src, 0, sizeof b->src);
    b->rx_len = io->receive(io->user, b->index, b->rx, b->type->max_packet, b->src);
    if (b->rx_len > b->type->max_packet) b->rx_len = b->type->max_packet;  // a transport may not overrun the buffer
    b->rx_at = 0;
  }
  const bool shown = b->rx_len > 0;
  set(b, kRxValid, shown);
  set(b, kRxData, shown ? b->rx[b->rx_at] : 0);
  if (has(b, kRxLast)) set(b, kRxLast, shown && b->rx_at + 1 == b->rx_len);
  if (has(b, kRxSrc)) set(b, kRxSrc, shown ? mac_value(b->src) : 0);
}

// Step 1: what the design drives into the blocks, settled before the edge.
void sample(kvfpga_blocks* b) {
  for (uint32_t i = 0; i < b->count; i++) {
    Block* k = &b->blocks[i];
    for (int r = 0; r < kRoles; r++)
      if (k->port[r] != kNone && k->to_block[r]) kvfpga_read(b->f, k->vector[r], k->in[r], 2);
  }
}

// Step 3, after the design's edge: each block takes its edge; `changed` when one of its outputs did.
int32_t update(kvfpga_blocks* b, const kvfpga_block_io* io, bool& changed, kvfpga_error* error) {
  static const kvfpga_block_io kNothing = {nullptr, nullptr, nullptr, nullptr, nullptr};
  if (!io) io = &kNothing;
  for (uint32_t i = 0; i < b->count; i++) {
    Block* k = &b->blocks[i];
    uint32_t before[kRoles][2];
    memcpy(before, k->out, sizeof before);
    if (has(k, kDuty)) {
      const uint32_t duty = (uint32_t)value(k->in[kDuty]), enable = k->in[kEnable][0] & 1u;
      if (io->pwm && (!k->pwm_known || duty != k->pwm_duty || enable != k->pwm_enable)) io->pwm(io->user, k->index, duty, enable);
      k->pwm_known = true;
      k->pwm_duty = duty;
      k->pwm_enable = enable;
    }
    uint32_t events = has(k, kTxValid) ? transmit(k, io) : 0;
    events |= io->status ? io->status(io->user, k->index) : 0;
    if (has(k, kLink)) set(k, kLink, (events & KVFPGA_IO_LINK) != 0);
    if (has(k, kTxDone)) set(k, kTxDone, (events & KVFPGA_IO_TX_DONE) != 0);
    if (has(k, kTxOk)) set(k, kTxOk, (events & KVFPGA_IO_TX_DONE) && (events & KVFPGA_IO_TX_OK));
    if (has(k, kRxOverrun)) set(k, kRxOverrun, (events & KVFPGA_IO_OVERRUN) != 0);
    if (has(k, kRxValid)) receive(k, io);
    if (memcmp(before, k->out, sizeof before) == 0) continue;  // the design already sees these outputs
    changed = true;
    if (int32_t s = write_outputs(b->f, k, error)) return s;
  }
  return KVFPGA_OK;
}

}  // namespace

extern "C" {

uint32_t kvfpga_block_type_count(void) { return KV_COUNT(kTypes); }

const kvfpga_block_type_info* kvfpga_block_type(uint32_t index) {
  return index < KV_COUNT(kTypes) ? &kTypes[index] : nullptr;
}

uint32_t kvfpga_blocks_measure(const kvfpga* f) {
  uint32_t n = kvfpga_block_count(f);
  if (n == 0) return 0;
  uint32_t bytes = align8(sizeof(kvfpga_blocks)) + align8(n * (uint32_t)sizeof(Block));
  for (uint32_t i = 0; i < n; i++) {
    kvfpga_block_info info;
    uint32_t t = 0;
    kvfpga_block(f, i, &info);
    if (const kvfpga_block_type_info* type = find_type(info.type, info.type_len, &t)) bytes += align8(2 * type->max_packet);
  }
  return bytes;
}

kvfpga_blocks* kvfpga_blocks_open(kvfpga* f, void* arena, uint32_t arena_bytes, kvfpga_error* error) {
  const uint32_t need = kvfpga_blocks_measure(f);
  if (((uintptr_t)arena & 7u) != 0) {
    if (error) *error = {KVFPGA_E_ALIGN, KVFPGA_KIND_NONE, 0, KVFPGA_FIELD_ARENA, 0, 8, (uint32_t)((uintptr_t)arena & 7u)};
    return nullptr;
  }
  if (arena_bytes < need || need == 0) {
    if (error) *error = {KVFPGA_E_ARENA, KVFPGA_KIND_NONE, 0, KVFPGA_FIELD_ARENA, 0, need, arena_bytes};
    return nullptr;
  }
  uint8_t* at = static_cast<uint8_t*>(arena);
  kvfpga_blocks* b = reinterpret_cast<kvfpga_blocks*>(at);
  b->f = f;
  b->count = kvfpga_block_count(f);
  b->blocks = reinterpret_cast<Block*>(at + align8(sizeof(kvfpga_blocks)));
  uint8_t* buffers = at + align8(sizeof(kvfpga_blocks)) + align8(b->count * (uint32_t)sizeof(Block));
  for (uint32_t i = 0; i < b->count; i++) {
    if (bind(f, i, &b->blocks[i], buffers, error) != KVFPGA_OK) return nullptr;
    Block* k = &b->blocks[i];
    if (has(k, kTxReady)) set(k, kTxReady, 1);
    if (write_outputs(f, k, error) != KVFPGA_OK) return nullptr;
  }
  return b;
}

int32_t kvfpga_blocks_edge(kvfpga_blocks* b, uint32_t clock_port, const kvfpga_block_io* io, kvfpga_error* error) {
  static const uint32_t kHigh = 1;
  sample(b);
  if (int32_t s = kvfpga_set_input(b->f, clock_port, &kHigh, 1, error)) return s;
  if (int32_t s = kvfpga_settle(b->f, error)) return s;
  bool changed = false;
  if (int32_t s = update(b, io, changed, error)) return s;
  // The blocks' new outputs, when one changed; settling with nothing new would only walk the registers again.
  return changed ? kvfpga_settle(b->f, error) : (int32_t)KVFPGA_OK;
}

}  // extern "C"
