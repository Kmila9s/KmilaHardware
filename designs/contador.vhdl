-- Demo de M-Puente: contador de 4 bits con reinicio síncrono y habilitación.
-- En la placa (maps/contador-esp32.json): q en cuatro LEDs, rst en el botón BOOT; en en GPIO13 con pull-up
-- (suelto = cuenta; un puente a GND la detiene).
library ieee;
use ieee.std_logic_1164.all;
use ieee.numeric_std.all;

entity contador is
  port (
    clk : in  std_logic;
    rst : in  std_logic;
    en  : in  std_logic;
    q   : out std_logic_vector(3 downto 0)
  );
end entity contador;

architecture rtl of contador is
  signal cuenta : unsigned(3 downto 0) := (others => '0');
begin
  process (clk)
  begin
    if rising_edge(clk) then
      if rst = '1' then
        cuenta <= (others => '0');
      elsif en = '1' then
        cuenta <= cuenta + 1;
      end if;
    end if;
  end process;
  q <= std_logic_vector(cuenta);
end architecture rtl;
