-- HW-E6: espnow_probe to a MAC no board has (02:00:00:00:00:01, locally administered): every send ends unconfirmed.
library ieee;
use ieee.std_logic_1164.all;

entity espnow_probe_nobody is
  port (clk, go : in std_logic;
        done, ok, heard : out std_logic_vector(15 downto 0);
        from : out std_logic_vector(47 downto 0));
end entity;

architecture rtl of espnow_probe_nobody is
begin
  probe : entity work.espnow_probe
    generic map (DEST => x"020000000001")
    port map (clk => clk, go => go, done => done, ok => ok, heard => heard, from => from);
end architecture;
