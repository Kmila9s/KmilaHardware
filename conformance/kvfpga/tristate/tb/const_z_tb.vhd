-- HW-E10: const_z through the four values of `a`, 10 ns each. The oracle traces its ports (tools/oracle.sh tristate).
library ieee;
use ieee.std_logic_1164.all;
use ieee.numeric_std.all;

entity const_z_tb is
end entity;

architecture sim of const_z_tb is
  signal a : std_logic_vector(1 downto 0) := "00";
  signal y : std_logic_vector(3 downto 0);
  signal off : std_logic;
begin
  dut : entity work.const_z port map (a => a, y => y, off => off);

  process
  begin
    for i in 0 to 3 loop
      a <= std_logic_vector(to_unsigned(i, 2));
      wait for 10 ns;
    end loop;
    wait;
  end process;
end architecture;
