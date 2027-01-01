# Bloques de la placa: la librería `kmila_hw` (HW-E6)

Un diseño VHDL o Verilog que corre en la FPGA virtual de la placa puede usar los periféricos de la ESP32: PWM, UART,
UDP por Wi-Fi, ESP-NOW y BLE. Cada uno es un **bloque**: un componente que el diseño instancia como cualquier otro.
Así se describe en HDL lo que en C/C++ se haría con sus drivers.

- **La librería es la recomendada, no una obligación** (D-HW30). El paquete `kmila_hw` trae las declaraciones de los
  componentes; un diseño también puede declararlos por su cuenta con los mismos nombres, genéricos y puertos.
- **Kmila no secuestra la placa** (D-HW29, D-HW34). Se reserva solo lo que necesita para hablar con la PC: la UART0, el
  puerto TCP 7269, el UDP 5353 (mDNS) y la red Wi-Fi que administra. Lo demás es del diseño. ESP-NOW usa el canal de
  esa red y BLE convive con el Wi-Fi.

## Cómo se usa
1. **Obtener la librería:** `kmila-board fpga library --out DIR` escribe tres archivos. La misma copia está en
   `hdl/kmila_hw/`.
   - `kmila_hw.vhd`: el paquete.
   - `kmila_hw.v`: las cajas negras para yosys.
   - `kmila_hw_models.vhd`: los modelos para simular (ver «En un simulador»).
   - Desde un programa: `HardBlockSources`, en `Kmila.Hardware.Boards`, da los mismos textos sin placa ni disco.
2. **En el diseño:** `use work.kmila_hw.all;` y una instancia con `port map`.
   - El `clk` del bloque va al **puerto de reloj del diseño**, el que da `FPGA_RUN`.
   - Una salida que no se usa va a `open`; una entrada que no se usa va a `'0'`.
3. **Sintetizar:** por ahora con el flujo de desarrollo (GHDL + yosys, `host/Kmila.Hardware.Oracle`); el sintetizador
   del producto llega con HW6.
   - Se analiza el paquete, **nunca una entidad del bloque**: GHDL deja la instancia sin ligar (avisa `-Wbinding`).
   - yosys lee `kmila_hw.v` con `read_verilog -lib`, así que cada bloque queda como una celda.
4. **Compilar para la placa:** `kmila-board fpga build --netlist design.json --map mapa.json --out d.kbit`. Los pines
   de cada bloque se eligen en el mapa, nunca en el VHDL. `kmila-board map new --model esp32-devkitc --netlist
   design.json --out mapa.json` escribe un mapa con cada bit de los puertos y cada pin de cada bloque por elegir:
   ```json
   "blocks": { "u_pwm": { "out": "LED" }, "u_uart": { "tx": "GPIO17", "rx": "GPIO16" } }
   ```
   Se revisan como los demás: que el pin exista, no esté reservado y sirva para eso, con un solo dueño por pin. Los pines
   de un mismo bloque sí pueden compartir uno: la UART con `tx` y `rx` en el mismo pin es su bucle de prueba.
5. **Cargar y correr:** `fpga load` y `fpga run` en modo temporizador o lo más rápido posible. En modo libre, sin reloj,
   los bloques no corren y `FPGA_RUN` lo rechaza diciendo por qué.

```vhdl
library ieee;
use ieee.std_logic_1164.all;
use work.kmila_hw.all;

entity eco is
  port (clk : in std_logic; led : out std_logic);
end entity;

architecture rtl of eco is
  signal data : std_logic_vector(7 downto 0);
  signal valid, ready : std_logic;
begin
  -- Lo que llega por la UART se devuelve tal cual.
  u_uart : kmila_uart
    generic map (BAUD => 115200)
    port map (clk => clk, tx_data => data, tx_valid => valid, tx_ready => ready,
              rx_data => data, rx_valid => valid, rx_ready => ready, rx_overrun => open);
  led <= valid;
end architecture;
```

## Tiempo: un bloque es un periférico síncrono (D-HW31)
- **Entradas del bloque** (lo que el diseño le manda): se toman **justo antes** del flanco de subida de `clk`.
- **Salidas del bloque**: cambian **con** ese flanco, como la salida de un registro.
  - En ese flanco, los registros del diseño ven todavía el valor anterior.
  - El valor nuevo se ve a partir del flanco siguiente.
- **No hay caminos combinacionales a través de un bloque.** Por eso la placa, la PC y el modelo VHDL dan los mismos
  ciclos.
- **En el núcleo** (D-HW32), las salidas del bloque son puertos con dirección 3 y sus entradas, puertos con dirección
  4 (`docs/KVFPGA.md`, «Formato 2»). En cada flanco de subida, el anfitrión:
  1. lee los puertos de dirección 4, ya asentados;
  2. sube el reloj y asienta: el diseño toma su flanco;
  3. calcula el bloque con lo leído y escribe sus puertos de dirección 3;
  4. asienta otra vez.

## Flujos de bytes: `valid` / `ready` / `last`
- **Los datos van de a un byte por flanco.**
  - Un byte pasa en el flanco en que `valid` y `ready` valen 1.
  - Quien manda sostiene el dato y `valid` hasta ese flanco.
  - `last` marca el último byte de un paquete (UDP, ESP-NOW, BLE).
- **Hacia el bloque** (`tx_*`): el diseño pone `tx_data`, `tx_last` y `tx_valid`; el bloque contesta con `tx_ready`.
  - `tx_ready` baja cuando la cola del bloque se llena: **la FPGA nunca espera a la radio**.
- **Desde el bloque** (`rx_*`): el bloque pone `rx_data`, `rx_last` y `rx_valid`; el diseño contesta con `rx_ready`.
  - Mientras `rx_ready` vale 0, el bloque guarda lo que llega en su cola.
  - Si la cola se llena, la UART lo avisa con `rx_overrun`, y los paquetes que no caben se descartan enteros.

## Los bloques
Todos tienen además `clk : in std_logic`. Los anchos son los de la tabla; `duty` tiene `RES_BITS` bits.

| Bloque | Genéricos | Puertos | Pines (mapa) |
|---|---|---|---|
| `kmila_pwm` | `FREQ_HZ` (1…40 000 000, 1000), `RES_BITS` (1…16, 8) | `duty`, `enable` | `out` |
| `kmila_uart` | `BAUD` (300…5 000 000, 115 200) | `tx_data[8]`, `tx_valid`, `tx_ready`, `rx_data[8]`, `rx_valid`, `rx_ready`, `rx_overrun` | `tx`, `rx` |
| `kmila_udp` | `LOCAL_PORT` (1…65 535, 4210), `REMOTE_PORT` (0…65 535, 0) | `tx_data[8]`, `tx_last`, `tx_valid`, `tx_ready`, `rx_data[8]`, `rx_last`, `rx_valid`, `rx_ready`, `link_up` | — (Wi-Fi) |
| `kmila_espnow` | — | `tx_dest[48]`, `tx_data[8]`, `tx_last`, `tx_valid`, `tx_ready`, `tx_done`, `tx_ok`, `rx_src[48]`, `rx_data[8]`, `rx_last`, `rx_valid`, `rx_ready` | — (radio) |
| `kmila_ble` | `NAME` (texto, hasta 29 bytes, `"kmila"`) | `connected`, `rx_data[8]`, `rx_last`, `rx_valid`, `rx_ready`, `tx_data[8]`, `tx_last`, `tx_valid`, `tx_ready` | — (radio) |

- **`kmila_pwm`:** el pin `out` vale 1 durante `duty / 2^RES_BITS` de cada periodo de `1/FREQ_HZ` segundos (LEDC).
  - `enable = '0'` deja el pin en 0.
  - El ciclo útil nuevo entra al empezar el periodo siguiente.
  - **Leer su pad con el reloj de la placa hace aliasing**, igual que en una FPGA real. El reloj del timer y el PWM
    salen del mismo cristal: si las dos frecuencias forman una fracción sencilla, las muestras caen siempre en las
    mismas fases del periodo del PWM, y cuáles son lo decide el arranque de la corrida.
    - **Ejemplo (HW-E10.1):** un PWM de 1 kHz al 25 % leído a 400 Hz (2.5 periodos por muestra) solo ve dos fases. Si
      ninguna cae en el 25 % alto, el diseño nunca ve el pad en 1 (`docs/mediciones/2026-12-25-record1-pwm.md`).
    - **Qué hacer:** una frecuencia que recorra todas las fases. Por ejemplo, 397 Hz avanza 0.518 de periodo por muestra
      y ve el pad alto en ~25 % de las muestras; la prueba de duty de la placa usa 3001 Hz.
    - **Otra opción:** el modo `Fastest`, que no queda en fase con el PWM.
- **`kmila_uart`:** 8 bits, sin paridad y 1 bit de parada, en una UART del hardware (UART1 o UART2), nunca en la
  UART0.
- **`kmila_udp`:**
  - escucha en `LOCAL_PORT`;
  - un paquete enviado va a `REMOTE_PORT` de quien mandó el último datagrama, o a su mismo puerto si `REMOTE_PORT` es 0;
  - antes de recibir el primero, lo enviado se descarta;
  - `link_up` vale 1 mientras la placa tiene red;
  - los puertos 7269 y 5353 son de Kmila y se rechazan.
- **`kmila_espnow`:**
  - `tx_dest` es la MAC de destino, tomada con el primer byte del paquete; `FF:FF:FF:FF:FF:FF` es difusión;
  - `tx_done` vale 1 durante un ciclo cuando la radio termina, y `tx_ok` dice si el destino confirmó (en difusión,
    siempre 1);
  - `rx_src` es la MAC de quien mandó el paquete que se está leyendo.
- **`kmila_ble`:**
  - un periférico que anuncia `NAME`;
  - lo que un central escribe llega por `rx_*`, un paquete por escritura;
  - lo que el diseño manda por `tx_*` sale como notificación;
  - `connected` vale 1 mientras hay un central;
  - BLE solo se enciende si el diseño lo usa, y se apaga al parar.

## En la PC
`kmila-board fpga sim --block <instancia>=<transporte>` corre los bloques con transportes virtuales (HW-E6 E6.4): el
mismo C++ de la placa, con otro transporte. `fpga record` y `fpga replay` (HW-E7, [`GRABACION.md`](GRABACION.md))
repiten en la PC lo que los bloques recibieron en la placa.

## En un simulador: `kmila_hw_models.vhd`
Para simular un diseño con bloques (Kmila, GHDL), se analiza `kmila_hw_models.vhd` junto con el paquete. Tiene una
entidad por bloque, con los mismos genéricos y puertos que su componente.
- **Hacen lo que el transporte `loop` de la PC:**
  - lo que el bloque envía le vuelve, un paquete a la vez;
  - cada envío se confirma en el mismo flanco (`tx_done` y `tx_ok` en 1);
  - el enlace (`link_up`, `connected`) vale 1 desde el primer flanco;
  - ESP-NOW oye todo lo que envía, sea cual sea `tx_dest`, con `rx_src` en 0.
- **Siguen la misma lógica de flanco que el núcleo** (`core/src/kvfpga_blocks.cpp`):
  - en cada flanco, primero el envío, luego los eventos y al final la recepción;
  - `tx_ready` vale 1 desde el principio;
  - un paquete más largo que el máximo del bloque se descarta entero, con `tx_done` y sin `tx_ok`.
- **Dicen con `report` lo que el diseño envía:** cada byte de la UART, cada paquete y cada cambio del PWM.
- **No son para síntesis.** En la placa, los bloques son sus periféricos: cajas negras para la red.
- **Cosimulación:** cada caso de `conformance/kvfpga/blocks/` corre en GHDL bajo su testbench (`tb/CASO_tb.vhd`), con los
  modelos. El oráculo guarda la traza de sus puertos (`tools/oracle.sh blocks`, `CASO.trace.gz`).
  `FpgaBlockCosimTests` la repite en la FPGA virtual con transportes `loop` y exige los mismos valores en cada
  intervalo.

## Lo que esta librería todavía no tiene
ADC, I2C, SPI y el resto de los periféricos se suman con el mismo mecanismo. Grabar lo que llega por radio y repetirlo
igual en la PC se hizo en HW-E7: [`GRABACION.md`](GRABACION.md).
