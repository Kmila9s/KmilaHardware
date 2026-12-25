-- HW-E10: constant 'Z' on ports: the two upper bits of `y` are never driven, nor is `off`; the two lower bits of `y`
-- follow `a`.
library ieee;
use ieee.std_logic_1164.all;

entity const_z is
  port (a : in std_logic_vector(1 downto 0);
        y : out std_logic_vector(3 downto 0);
        off : out std_logic);
end entity;

architecture rtl of const_z is
begin
  y <= "ZZ" & a;
  off <= 'Z';
end architecture;
