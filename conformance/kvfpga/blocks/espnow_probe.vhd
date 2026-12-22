-- HW-E6: ESP-NOW packets of one byte, "K", to DEST, one after the other, while `go` is 1; it counts the sends the
-- radio finished (done) and the ones confirmed (ok), and the packets it received (heard, from `from`).
library ieee;
use ieee.std_logic_1164.all;
use ieee.numeric_std.all;
use work.kmila_hw.all;

entity espnow_probe is
  generic (DEST : std_logic_vector(47 downto 0) := x"FFFFFFFFFFFF");
  port (clk, go : in std_logic;
        done, ok, heard : out std_logic_vector(15 downto 0);
        from : out std_logic_vector(47 downto 0));
end entity;

architecture rtl of espnow_probe is
  signal tx_done, tx_ok, rx_valid : std_logic;
  signal rx_src : std_logic_vector(47 downto 0);
  signal n_done, n_ok, n_heard : unsigned(15 downto 0) := (others => '0');
  signal last_from : std_logic_vector(47 downto 0) := (others => '0');
begin
  u_now : kmila_espnow
    port map (clk => clk, tx_dest => DEST, tx_data => x"4B", tx_last => '1', tx_valid => go, tx_ready => open,
              tx_done => tx_done, tx_ok => tx_ok, rx_src => rx_src, rx_data => open, rx_last => open,
              rx_valid => rx_valid, rx_ready => '1');

  process (clk)
  begin
    if rising_edge(clk) then
      if tx_done = '1' then
        n_done <= n_done + 1;
        if tx_ok = '1' then
          n_ok <= n_ok + 1;
        end if;
      end if;
      if rx_valid = '1' then
        n_heard <= n_heard + 1;
        last_from <= rx_src;
      end if;
    end if;
  end process;

  done <= std_logic_vector(n_done);
  ok <= std_logic_vector(n_ok);
  heard <= std_logic_vector(n_heard);
  from <= last_from;
end architecture;
