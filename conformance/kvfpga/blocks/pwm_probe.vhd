-- HW-E6: a PWM at FREQ_HZ (1 kHz), 25 % on (duty 64 of 256) while `enable` is 1, and the design reads its own pad
-- (`pad`, an input on the PWM's pin): it counts its cycles (samples), those with the pad high, and the pad's rising
-- edges. The board's test reads them twice: duty = Δhigh / Δsamples, frequency = Δrises / Δt.
library ieee;
use ieee.std_logic_1164.all;
use ieee.numeric_std.all;
use work.kmila_hw.all;

entity pwm_probe is
  generic (FREQ_HZ : natural := 1000);
  port (clk, enable, pad : in std_logic;
        samples, high, rises : out std_logic_vector(31 downto 0));
end entity;

architecture rtl of pwm_probe is
  signal n_samples, n_high, n_rises : unsigned(31 downto 0) := (others => '0');
  signal last : std_logic := '0';
begin
  u_pwm : kmila_pwm
    generic map (FREQ_HZ => FREQ_HZ, RES_BITS => 8)
    port map (clk => clk, duty => x"40", enable => enable);

  process (clk)
  begin
    if rising_edge(clk) then
      n_samples <= n_samples + 1;
      if pad = '1' then
        n_high <= n_high + 1;
      end if;
      if pad = '1' and last = '0' then
        n_rises <= n_rises + 1;
      end if;
      last <= pad;
    end if;
  end process;

  samples <= std_logic_vector(n_samples);
  high <= std_logic_vector(n_high);
  rises <= std_logic_vector(n_rises);
end architecture;
