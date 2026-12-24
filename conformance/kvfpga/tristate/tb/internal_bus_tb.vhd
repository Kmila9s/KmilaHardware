-- HW-E10: internal_bus through every combination of its inputs, 10 ns each. The oracle traces its ports
-- (tools/oracle.sh tristate).
library ieee;
use ieee.std_logic_1164.all;
use ieee.numeric_std.all;

entity internal_bus_tb is
end entity;

architecture sim of internal_bus_tb is
  signal sel : std_logic := '0';
  signal a, b : std_logic_vector(3 downto 0) := "0000";
  signal y : std_logic_vector(3 downto 0);
begin
  dut : entity work.internal_bus port map (sel => sel, a => a, b => b, y => y);

  process
    variable v : unsigned(8 downto 0);
  begin
    for i in 0 to 511 loop
      v := to_unsigned(i, 9);
      sel <= v(0);
      a <= std_logic_vector(v(4 downto 1));
      b <= std_logic_vector(v(8 downto 5));
      wait for 10 ns;
    end loop;
    wait;
  end process;
end architecture;
