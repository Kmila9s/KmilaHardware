-- HW-E6: ESP-NOW packets of 1 to 5 bytes and then one of 251 (longer than the 250 a packet carries: dropped whole),
-- over and over while `go` is 1, each byte the next of a count; it reads what it hears with rx_ready down one cycle in
-- four. It counts the sends finished (done) and confirmed (ok), the packets and bytes heard, their xor (sum) and the
-- length of the last packet heard. For the cosimulation: packets of several bytes, `last`, a reader that waits, a drop.
library ieee;
use ieee.std_logic_1164.all;
use ieee.numeric_std.all;
use work.kmila_hw.all;

entity espnow_burst is
  port (clk, go : in std_logic;
        done, ok, packets, bytes : out std_logic_vector(15 downto 0);
        sum, last_len : out std_logic_vector(7 downto 0));
end entity;

architecture rtl of espnow_burst is
  signal tx_ready, tx_last, tx_done, tx_ok, rx_valid, rx_last, rx_ready : std_logic;
  signal rx_data : std_logic_vector(7 downto 0);
  signal seq : unsigned(7 downto 0) := (others => '0');       -- the next byte sent
  signal len : unsigned(8 downto 0) := to_unsigned(1, 9);     -- the length of the packet being sent
  signal at : unsigned(8 downto 0) := (others => '0');        -- its byte being sent
  signal tick : unsigned(1 downto 0) := (others => '0');
  signal n_done, n_ok, n_packets, n_bytes : unsigned(15 downto 0) := (others => '0');
  signal x : std_logic_vector(7 downto 0) := (others => '0');
  signal run_len, got_len : unsigned(7 downto 0) := (others => '0');
begin
  u_now : kmila_espnow
    port map (clk => clk, tx_dest => x"FFFFFFFFFFFF", tx_data => std_logic_vector(seq), tx_last => tx_last, tx_valid => go,
              tx_ready => tx_ready, tx_done => tx_done, tx_ok => tx_ok, rx_src => open, rx_data => rx_data,
              rx_last => rx_last, rx_valid => rx_valid, rx_ready => rx_ready);

  tx_last <= '1' when at = len - 1 else '0';
  rx_ready <= '0' when tick = 3 else '1';

  process (clk)
  begin
    if rising_edge(clk) then
      tick <= tick + 1;
      if go = '1' and tx_ready = '1' then
        seq <= seq + 1;
        if tx_last = '1' then
          at <= (others => '0');
          if len = 5 then
            len <= to_unsigned(251, 9);
          elsif len = 251 then
            len <= to_unsigned(1, 9);
          else
            len <= len + 1;
          end if;
        else
          at <= at + 1;
        end if;
      end if;
      if tx_done = '1' then
        n_done <= n_done + 1;
        if tx_ok = '1' then
          n_ok <= n_ok + 1;
        end if;
      end if;
      if rx_valid = '1' and rx_ready = '1' then
        n_bytes <= n_bytes + 1;
        x <= x xor rx_data;
        if rx_last = '1' then
          n_packets <= n_packets + 1;
          got_len <= run_len + 1;
          run_len <= (others => '0');
        else
          run_len <= run_len + 1;
        end if;
      end if;
    end if;
  end process;

  done <= std_logic_vector(n_done);
  ok <= std_logic_vector(n_ok);
  packets <= std_logic_vector(n_packets);
  bytes <= std_logic_vector(n_bytes);
  sum <= x;
  last_len <= std_logic_vector(got_len);
end architecture;
