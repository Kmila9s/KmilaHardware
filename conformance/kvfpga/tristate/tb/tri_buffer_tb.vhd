-- HW-E10: tri_buffer through every combination of its inputs, 10 ns each. The oracle traces its ports
-- (tools/oracle.sh tristate).
library ieee;
use ieee.std_logic_1164.all;
use ieee.numeric_std.all;

entity tri_buffer_tb is
end entity;

architecture sim of tri_buffer_tb is
  signal a, oe, oe_bus, oe_p : std_logic := '0';
  signal d : std_logic_vector(3 downto 0) := "0000";
  signal y : std_logic;
  signal bus_out, p_out : std_logic_vector(3 downto 0);
begin
  dut : entity work.tri_buffer
    port map (a => a, oe => oe, oe_bus => oe_bus, oe_p => oe_p, d => d, y => y, bus_out => bus_out, p_out => p_out);

  process
    variable v : unsigned(7 downto 0);
  begin
    for i in 0 to 255 loop
      v := to_unsigned(i, 8);
      a <= v(0);
      oe <= v(1);
      oe_bus <= v(2);
      oe_p <= v(3);
      d <= std_logic_vector(v(7 downto 4));
      wait for 10 ns;
    end loop;
    wait;
  end process;
end architecture;
