-- HW-E10: open_drain on a line with a pull-up (a weak 'H') and another device (`device`, '0' or 'Z'): the design pulls
-- low, lets go, the device pulls low, both pull low, the device lets go. Inputs change on the clock's falling edges.
-- The oracle traces its ports (tools/oracle.sh tristate).
library ieee;
use ieee.std_logic_1164.all;

entity open_drain_tb is
end entity;

architecture sim of open_drain_tb is
  signal clk, pull_low : std_logic := '0';
  signal sda, level : std_logic;
  signal device : std_logic := 'Z';
  signal held : std_logic_vector(3 downto 0);
begin
  dut : entity work.open_drain port map (clk => clk, pull_low => pull_low, sda => sda, level => level, held => held);
  sda <= 'H';
  sda <= device;

  clock : process
  begin
    for i in 1 to 14 loop
      wait for 5 ns;
      clk <= '1';
      wait for 5 ns;
      clk <= '0';
    end loop;
    wait;
  end process;

  stimulus : process
  begin
    wait until falling_edge(clk);
    pull_low <= '1';
    wait until falling_edge(clk);
    wait until falling_edge(clk);
    pull_low <= '0';
    wait until falling_edge(clk);
    device <= '0';
    wait until falling_edge(clk);
    wait until falling_edge(clk);
    pull_low <= '1';
    wait until falling_edge(clk);
    device <= 'Z';
    wait until falling_edge(clk);
    pull_low <= '0';
    wait;
  end process;
end architecture;
