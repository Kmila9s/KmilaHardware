// periodic_timer.h: one GPTimer setup for io.cpp and fpga.cpp.
#include "periodic_timer.h"

namespace bridge {

esp_err_t periodic_timer_create(gptimer_alarm_cb_t on_alarm, void* arg, gptimer_handle_t& out) {
  out = nullptr;
  gptimer_config_t config = {};
  config.clk_src = GPTIMER_CLK_SRC_DEFAULT;
  config.direction = GPTIMER_COUNT_UP;
  config.resolution_hz = 1000000;  // the periods are in microseconds
  gptimer_event_callbacks_t callbacks = {};
  callbacks.on_alarm = on_alarm;
  gptimer_handle_t t = nullptr;
  esp_err_t err = gptimer_new_timer(&config, &t);
  if (err == ESP_OK) err = gptimer_register_event_callbacks(t, &callbacks, arg);
  if (err == ESP_OK) err = gptimer_enable(t);
  if (err != ESP_OK) {
    if (t) gptimer_del_timer(t);
    return err;
  }
  out = t;
  return ESP_OK;
}

esp_err_t periodic_timer_start(gptimer_handle_t t, uint32_t period_us) {
  gptimer_alarm_config_t alarm = {};
  alarm.alarm_count = period_us;
  alarm.reload_count = 0;
  alarm.flags.auto_reload_on_alarm = true;
  esp_err_t err = gptimer_set_raw_count(t, 0);
  if (err == ESP_OK) err = gptimer_set_alarm_action(t, &alarm);
  if (err == ESP_OK) err = gptimer_start(t);
  return err;
}

esp_err_t periodic_timer_stop(gptimer_handle_t t) {
  const esp_err_t err = gptimer_stop(t);
  return err == ESP_ERR_INVALID_STATE ? ESP_OK : err;  // INVALID_STATE: it was not running
}

}  // namespace bridge
