-- HW-E6: pwm_probe_slow with the board's blocks as kmila_hw_models.vhd simulates them (the PC's loop transport), 100 cycles of
-- a 100 MHz clock; its other inputs held. The oracle traces its ports for the cosimulation (tools/oracle.sh blocks).
library ieee;
use ieee.std_logic_1164.all;

entity pwm_probe_slow_tb is
end entity;

architecture sim of pwm_probe_slow_tb is
  signal clk : std_logic := '0';
  signal samples, high, rises : std_logic_vector(31 downto 0);
begin
  dut : entity work.pwm_probe_slow
    port map (clk => clk, enable => '1', pad => '0', samples => samples, high => high, rises => rises);

  process
  begin
    for i in 1 to 100 loop
      wait for 5 ns;
      clk <= '1';
      wait for 5 ns;
      clk <= '0';
    end loop;
    wait;
  end process;
end architecture;
