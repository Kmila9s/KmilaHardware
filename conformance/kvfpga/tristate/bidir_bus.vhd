-- HW-E10: a register on a bidirectional bus. With `we` = 1 it takes the bus at the clock's rising edge; with `oe` = 1
-- it drives the bus. `seen` is the bus as the design reads it: its own value while it drives.
library ieee;
use ieee.std_logic_1164.all;

entity bidir_bus is
  port (clk, we, oe : in std_logic;
        data : inout std_logic_vector(7 downto 0);
        q, seen : out std_logic_vector(7 downto 0));
end entity;

architecture rtl of bidir_bus is
  signal r : std_logic_vector(7 downto 0) := (others => '0');
begin
  process (clk)
  begin
    if rising_edge(clk) then
      if we = '1' then
        r <= data;
      end if;
    end if;
  end process;

  data <= r when oe = '1' else (others => 'Z');
  q <= r;
  seen <= data;
end architecture;
