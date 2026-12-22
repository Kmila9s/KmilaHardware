-- HW-E6: uart_probe at 921 600 baud.
library ieee;
use ieee.std_logic_1164.all;

entity uart_probe_fast is
  port (clk : in std_logic;
        sent, good, bad : out std_logic_vector(15 downto 0));
end entity;

architecture rtl of uart_probe_fast is
begin
  probe : entity work.uart_probe
    generic map (BAUD => 921600)
    port map (clk => clk, sent => sent, good => good, bad => bad);
end architecture;
