-- HW-E10: two tri-state drivers on an internal signal; `sel` chooses which one drives. A real FPGA has no tri-state
-- inside, so synthesis makes it a multiplexer (yosys's tribuf -logic); `y` reads the bus.
library ieee;
use ieee.std_logic_1164.all;

entity internal_bus is
  port (sel : in std_logic;
        a, b : in std_logic_vector(3 downto 0);
        y : out std_logic_vector(3 downto 0));
end entity;

architecture rtl of internal_bus is
  signal bus_i : std_logic_vector(3 downto 0);
begin
  bus_i <= a when sel = '0' else (others => 'Z');
  bus_i <= b when sel = '1' else (others => 'Z');
  y <= bus_i;
end architecture;
