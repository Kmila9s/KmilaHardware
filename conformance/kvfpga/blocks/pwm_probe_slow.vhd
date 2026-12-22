-- HW-E6: pwm_probe at 50 Hz, for its frequency: its 5 ms on are longer than any pause of the board's sampling (the
-- bridge loop's turn, 1 ms), so the design counts every period's rising edge.
library ieee;
use ieee.std_logic_1164.all;

entity pwm_probe_slow is
  port (clk, enable, pad : in std_logic;
        samples, high, rises : out std_logic_vector(31 downto 0));
end entity;

architecture rtl of pwm_probe_slow is
begin
  probe : entity work.pwm_probe
    generic map (FREQ_HZ => 50)
    port map (clk => clk, enable => enable, pad => pad, samples => samples, high => high, rises => rises);
end architecture;
