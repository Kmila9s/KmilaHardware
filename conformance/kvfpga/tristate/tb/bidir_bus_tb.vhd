-- HW-E10: bidir_bus with the testbench as the other device on the bus (`ext`, 'Z' while the design drives): it writes
-- A5, reads it back, writes 3C, reads it, lets the design take its own value, drives the bus from outside, and ends
-- with nobody driving it ('Z'). Inputs change on the clock's falling edges. The oracle traces its ports (tools/oracle.sh tristate).
library ieee;
use ieee.std_logic_1164.all;

entity bidir_bus_tb is
end entity;

architecture sim of bidir_bus_tb is
  signal clk, we, oe : std_logic := '0';
  signal data, q, seen : std_logic_vector(7 downto 0);
  signal ext : std_logic_vector(7 downto 0) := (others => 'Z');
begin
  dut : entity work.bidir_bus port map (clk => clk, we => we, oe => oe, data => data, q => q, seen => seen);
  data <= ext;

  clock : process
  begin
    for i in 1 to 16 loop
      wait for 5 ns;
      clk <= '1';
      wait for 5 ns;
      clk <= '0';
    end loop;
    wait;
  end process;

  stimulus : process
  begin
    ext <= x"A5";
    we <= '1';
    wait until falling_edge(clk);
    we <= '0';
    ext <= (others => 'Z');
    oe <= '1';
    wait until falling_edge(clk);
    wait until falling_edge(clk);
    oe <= '0';
    ext <= x"3C";
    wait until falling_edge(clk);
    we <= '1';
    wait until falling_edge(clk);
    we <= '0';
    ext <= (others => 'Z');
    oe <= '1';
    wait until falling_edge(clk);
    we <= '1';
    wait until falling_edge(clk);
    wait until falling_edge(clk);
    we <= '0';
    oe <= '0';
    ext <= x"0F";
    wait until falling_edge(clk);
    ext <= (others => 'Z');
    oe <= '1';
    wait until falling_edge(clk);
    oe <= '0';  -- nobody drives the bus: it floats ('Z')
    wait;
  end process;
end architecture;
