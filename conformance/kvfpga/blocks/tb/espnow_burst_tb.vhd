-- HW-E6: espnow_burst with the board's blocks as kmila_hw_models.vhd simulates them (the PC's loop transport), 1200
-- cycles of a 100 MHz clock (four rounds of packets with their drop); go held at 1. The oracle traces its ports for the
-- cosimulation (tools/oracle.sh blocks).
library ieee;
use ieee.std_logic_1164.all;
use ieee.numeric_std.all;

entity espnow_burst_tb is
end entity;

architecture sim of espnow_burst_tb is
  signal clk : std_logic := '0';
  signal done, ok, packets, bytes : std_logic_vector(15 downto 0);
  signal sum, last_len : std_logic_vector(7 downto 0);
begin
  dut : entity work.espnow_burst
    port map (clk => clk, go => '1', done => done, ok => ok, packets => packets, bytes => bytes, sum => sum, last_len => last_len);

  process
  begin
    for i in 1 to 1200 loop
      wait for 5 ns;
      clk <= '1';
      wait for 5 ns;
      clk <= '0';
    end loop;
    report "espnow_burst: " & to_string(to_integer(unsigned(done))) & " done, " & to_string(to_integer(unsigned(ok))) & " ok, " &
           to_string(to_integer(unsigned(packets))) & " packets of " & to_string(to_integer(unsigned(bytes))) & " bytes heard";
    wait;
  end process;
end architecture;
