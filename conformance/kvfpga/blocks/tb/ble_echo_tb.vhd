-- HW-E6: ble_echo with the board's blocks as kmila_hw_models.vhd simulates them (the PC's loop transport), 50 cycles of
-- a 100 MHz clock; its other inputs held. The oracle traces its ports for the cosimulation (tools/oracle.sh blocks).
library ieee;
use ieee.std_logic_1164.all;

entity ble_echo_tb is
end entity;

architecture sim of ble_echo_tb is
  signal clk : std_logic := '0';
  signal connected : std_logic;
  signal echoed : std_logic_vector(15 downto 0);
begin
  dut : entity work.ble_echo
    port map (clk => clk, connected => connected, echoed => echoed);

  process
  begin
    for i in 1 to 50 loop
      wait for 5 ns;
      clk <= '1';
      wait for 5 ns;
      clk <= '0';
    end loop;
    wait;
  end process;
end architecture;
