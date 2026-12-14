-- Copia al pie de la letra del ejemplo Contador_9999 de Kmila (principio rector: el diseño no se cambia):
-- App/Kmila/Kmila.Shared/Services/Examples/ExampleCatalog.Counters.cs, commit ea727dd de Kmila.
-- En la placa: maps/contador_9999-esp32.json (display de 4 dígitos multiplexado, ánodo común).
library IEEE;
use IEEE.STD_LOGIC_1164.ALL;
use IEEE.NUMERIC_STD.ALL;

-- 0-9999 counter on a 4-digit multiplexed common-anode 7-segment bank.
-- NOTE: CLK_FREQ (50) and MUX_FREQ (5) are sim-scaled so both the 1-second
-- increment and the display multiplexing are visible in an interactive run.
-- Real board values: CLK_FREQ = 50_000_000, MUX_FREQ ~= 50_000.
entity Contador_9999 is
    Port (
        clk       : in  STD_LOGIC;
        reset     : in  STD_LOGIC;
        segmentos : out STD_LOGIC_VECTOR(6 downto 0);
        anodos    : out STD_LOGIC_VECTOR(3 downto 0)
    );
end Contador_9999;

architecture Behavioral of Contador_9999 is

    constant CLK_FREQ   : integer := 50;             -- sim-scaled (real: 50_000_000)
    constant ONE_SECOND : integer := CLK_FREQ - 1;
    constant MUX_FREQ   : integer := 5;              -- sim-scaled (real: ~50_000)

    signal contador     : integer range 0 to 9999 := 0;
    signal contador_clk : integer range 0 to ONE_SECOND := 0;

    signal contador_mux : integer range 0 to MUX_FREQ - 1 := 0;
    signal selector     : integer range 0 to 3 := 0;

    signal unidad  : integer range 0 to 9 := 0;
    signal decena  : integer range 0 to 9 := 0;
    signal centena : integer range 0 to 9 := 0;
    signal millar  : integer range 0 to 9 := 0;

    signal digito_actual : integer range 0 to 9 := 0;

begin

    -- Main divider: +1 count per "second".
    process(clk, reset)
    begin
        if reset = '1' then
            contador_clk <= 0;
            contador <= 0;
        elsif rising_edge(clk) then
            if contador_clk = ONE_SECOND then
                contador_clk <= 0;
                if contador = 9999 then
                    contador <= 0;
                else
                    contador <= contador + 1;
                end if;
            else
                contador_clk <= contador_clk + 1;
            end if;
        end if;
    end process;

    -- Multiplex divider: cycle the active digit.
    process(clk, reset)
    begin
        if reset = '1' then
            contador_mux <= 0;
            selector <= 0;
        elsif rising_edge(clk) then
            if contador_mux = MUX_FREQ - 1 then
                contador_mux <= 0;
                if selector = 3 then
                    selector <= 0;
                else
                    selector <= selector + 1;
                end if;
            else
                contador_mux <= contador_mux + 1;
            end if;
        end if;
    end process;

    -- Split the number into 4 digits.
    unidad  <= contador mod 10;
    decena  <= (contador / 10) mod 10;
    centena <= (contador / 100) mod 10;
    millar  <= contador / 1000;

    -- Select the active display (anodos active-low).
    process(selector, unidad, decena, centena, millar)
    begin
        case selector is
            when 0 =>
                digito_actual <= unidad;
                anodos <= "1110";
            when 1 =>
                digito_actual <= decena;
                anodos <= "1101";
            when 2 =>
                digito_actual <= centena;
                anodos <= "1011";
            when others =>
                digito_actual <= millar;
                anodos <= "0111";
        end case;
    end process;

    -- BCD to 7-segment. segmentos(6 downto 0) = abcdefg, common anode.
    process(digito_actual)
    begin
        case digito_actual is
            when 0 => segmentos <= "0000001";
            when 1 => segmentos <= "1001111";
            when 2 => segmentos <= "0010010";
            when 3 => segmentos <= "0000110";
            when 4 => segmentos <= "1001100";
            when 5 => segmentos <= "0100100";
            when 6 => segmentos <= "0100000";
            when 7 => segmentos <= "0001111";
            when 8 => segmentos <= "0000000";
            when 9 => segmentos <= "0000100";
            when others => segmentos <= "1111111";
        end case;
    end process;

end Behavioral;
