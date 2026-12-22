-- HW-E6: a BLE peripheral named "kmila-eco": what a central writes comes back as a notification; `echoed` counts.
library ieee;
use ieee.std_logic_1164.all;
use ieee.numeric_std.all;
use work.kmila_hw.all;

entity ble_echo is
  port (clk : in std_logic;
        connected : out std_logic;
        echoed : out std_logic_vector(15 downto 0));
end entity;

architecture rtl of ble_echo is
  signal data : std_logic_vector(7 downto 0);
  signal last, valid, ready : std_logic;
  signal n : unsigned(15 downto 0) := (others => '0');
begin
  u_ble : kmila_ble
    generic map (NAME => "kmila-eco")
    port map (clk => clk, connected => connected, rx_data => data, rx_last => last, rx_valid => valid,
              rx_ready => ready, tx_data => data, tx_last => last, tx_valid => valid, tx_ready => ready);

  process (clk)
  begin
    if rising_edge(clk) then
      if valid = '1' and ready = '1' and last = '1' then
        n <= n + 1;
      end if;
    end if;
  end process;

  echoed <= std_logic_vector(n);
end architecture;
