-- HW-E10: two_drivers_out through every combination of its inputs, 10 ns each. The oracle traces its ports
-- (tools/oracle.sh tristate).
library ieee;
use ieee.std_logic_1164.all;
use ieee.numeric_std.all;

entity two_drivers_out_tb is
end entity;

architecture sim of two_drivers_out_tb is
  signal en_a, en_b : std_logic := '0';
  signal a, b, y : std_logic_vector(1 downto 0) := "00";
begin
  dut : entity work.two_drivers_out port map (en_a => en_a, en_b => en_b, a => a, b => b, y => y);

  process
    variable v : unsigned(5 downto 0);
  begin
    for i in 0 to 63 loop
      v := to_unsigned(i, 6);
      en_a <= v(0);
      en_b <= v(1);
      a <= std_logic_vector(v(3 downto 2));
      b <= std_logic_vector(v(5 downto 4));
      wait for 10 ns;
    end loop;
    wait;
  end process;
end architecture;
