-- HW-E6: a PWM at 1 kHz, 25 % on (duty 64 of 256) while `enable` is 1; the board's test samples its pin.
library ieee;
use ieee.std_logic_1164.all;
use work.kmila_hw.all;

entity pwm_probe is
  port (clk, enable : in std_logic;
        on_now : out std_logic);
end entity;

architecture rtl of pwm_probe is
begin
  u_pwm : kmila_pwm
    generic map (FREQ_HZ => 1000, RES_BITS => 8)
    port map (clk => clk, duty => x"40", enable => enable);
  on_now <= enable;
end architecture;
