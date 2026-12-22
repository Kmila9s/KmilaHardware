-- HW-E6: what arrives on UDP port 4210 goes back to its sender, packet for packet; `echoed` counts the packets.
library ieee;
use ieee.std_logic_1164.all;
use ieee.numeric_std.all;
use work.kmila_hw.all;

entity udp_echo is
  port (clk : in std_logic;
        link : out std_logic;
        echoed : out std_logic_vector(15 downto 0));
end entity;

architecture rtl of udp_echo is
  signal data : std_logic_vector(7 downto 0);
  signal last, valid, ready : std_logic;
  signal n : unsigned(15 downto 0) := (others => '0');
begin
  u_udp : kmila_udp
    generic map (LOCAL_PORT => 4210, REMOTE_PORT => 0)
    port map (clk => clk, tx_data => data, tx_last => last, tx_valid => valid, tx_ready => ready,
              rx_data => data, rx_last => last, rx_valid => valid, rx_ready => ready, link_up => link);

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
