-- HW-E10: two tri-state drivers on an output port, each with its enable. With both off the port is 'Z'; with both on
-- they fight where they differ (GHDL resolves 'X' there; the virtual FPGA does not model the fight: the circuit does).
library ieee;
use ieee.std_logic_1164.all;

entity two_drivers_out is
  port (en_a, en_b : in std_logic;
        a, b : in std_logic_vector(1 downto 0);
        y : out std_logic_vector(1 downto 0));
end entity;

architecture rtl of two_drivers_out is
begin
  y <= a when en_a = '1' else (others => 'Z');
  y <= b when en_b = '1' else (others => 'Z');
end architecture;
