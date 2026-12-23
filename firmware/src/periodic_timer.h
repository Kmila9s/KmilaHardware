// The microsecond GPTimer that the board clock and the displays (io.cpp) and the FPGA's clock (fpga.cpp) share: made
// once with its interrupt handler, then started with a period and stopped as often as needed. Its interrupt is allocated
// on the core that creates it.
#pragma once
#include <driver/gptimer.h>

namespace bridge {

// A timer that calls `on_alarm(..., arg)` from its interrupt every period once started. ESP_OK, or the driver's error
// with `out` left null (no timer taken).
esp_err_t periodic_timer_create(gptimer_alarm_cb_t on_alarm, void* arg, gptimer_handle_t& out);

// Alarms every `period_us`, the first one a full period from now.
esp_err_t periodic_timer_start(gptimer_handle_t t, uint32_t period_us);

// No more alarms; ESP_OK also when it was not running.
esp_err_t periodic_timer_stop(gptimer_handle_t t);

}  // namespace bridge
