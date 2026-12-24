-- HW-E10: an open-drain line, as on I2C: the design only pulls it low (`pull_low` = 1) or lets it go ('Z'). `level` is
-- the line as the design reads it; `held` counts the rising clock edges with the line low, by any device, up to 15.
library ieee;
use ieee.std_logic_1164.all;
use ieee.numeric_std.all;

entity open_drain is
  port (clk, pull_low : in std_logic;
        sda : inout std_logic;
        level : out std_logic;
        held : out std_logic_vector(3 downto 0));
end entity;

architecture rtl of open_drain is
  signal n : unsigned(3 downto 0) := (others => '0');
begin
  sda <= '0' when pull_low = '1' else 'Z';
  level <= sda;

  process (clk)
  begin
    if rising_edge(clk) then
      if sda = '0' and n /= 15 then
        n <= n + 1;
      end if;
    end if;
  end process;

  held <= std_logic_vector(n);
end architecture;
