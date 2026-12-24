-- HW-E10: tri-state outputs as students write them. `y`: one bit with a conditional assignment; `bus_out`: four bits
-- released with (others => 'Z'); `p_out`: the same from a process with if/else. Each drives while its enable is 1 and
-- is 'Z' otherwise (docs/KVFPGA.md «Z e inout»).
library ieee;
use ieee.std_logic_1164.all;

entity tri_buffer is
  port (a, oe, oe_bus, oe_p : in std_logic;
        d : in std_logic_vector(3 downto 0);
        y : out std_logic;
        bus_out, p_out : out std_logic_vector(3 downto 0));
end entity;

architecture rtl of tri_buffer is
begin
  y <= a when oe = '1' else 'Z';
  bus_out <= d when oe_bus = '1' else (others => 'Z');

  process (oe_p, d)
  begin
    if oe_p = '1' then
      p_out <= not d;
    else
      p_out <= (others => 'Z');
    end if;
  end process;
end architecture;
