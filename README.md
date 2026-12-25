# KmilaHardware

**ES** · Kmila en el mundo físico: placas (ESP32, Arduino, Pico) como manos y ojos de Kmila, firmware propio y,
más adelante, una FPGA virtual que corre en la placa o dentro de Kmila. Vertiente «hardware y circuitos»
(regla 37 del handoff; planes `PLAN_2026-12-12_hardware_y_circuitos.md` y `PLAN_2026-12-12_hw_E1_repo_y_puente.md`
en el repo Documentation).

**EN** · Kmila in the physical world: boards (ESP32, Arduino, Pico) as Kmila's hands and eyes, our own firmware and,
later, a virtual FPGA running on the board or inside Kmila.

## Tres modos / Three modes
| Modo | Qué hace | Estado |
|---|---|---|
| **M-Puente** | Kmila simula el HDL; la placa solo mueve pines (LEDs, botones, switches). Sin diseño cargado: apagada, no guarda nada. | E1 (este repo) |
| **M-FPGA-placa** | Kmila carga su propio bitstream a la placa; persiste al apagarla y corre sin Kmila. | HW-E5 (HW5, «Uso (M-FPGA-placa)») |
| **M-FPGA-Kmila** | El mismo núcleo de FPGA virtual, emulado dentro de Kmila, sin hardware. | HW-E4 (HW4, [`docs/KVFPGA.md`](docs/KVFPGA.md)) |

Cada firmware tiene dos variantes: **debug** (bus de depuración propio: logs y contadores) y **raw** (sin watchers,
toda la placa para el diseño). Ver [`docs/ARQUITECTURA.md`](docs/ARQUITECTURA.md) y
[`docs/PROTOCOLO.md`](docs/PROTOCOLO.md).

## Estructura
| Carpeta | Contenido |
|---|---|
| `boards/` | Modelo de tarjeta: `schema.json` y una ficha por placa, con sus datos eléctricos (`sources`, `power`, `electrical`: niveles con su corriente de prueba, corrientes por pin, por grupo y total como máximo absoluto —daño— y recomendado —aviso—, pulls, tolerancia a 5 V, regulador), cada número con su hoja de datos y su tabla, en el formato de fuentes de KmilaCircuits (`BoardModel.ElectricalOf` los da por pin). `kmila-board --boards` lee la carpeta tal como está; `BoardCatalog.BuiltIn` (en `Kmila.Hardware.Boards`) trae las fichas con que se compiló: editar una ficha pide recompilar. Una ficha sin `firmware` es **solo de catálogo** (Pi Zero, ATF22V10C, GAL22V10, GAL16V8): sirve al simulador de circuitos y el puente la rechaza |
| `maps/` | Mapas puerto del diseño → pin de la placa |
| `designs/` | Diseños de demostración |
| `conformance/` | Vectores del protocolo, los mismos para C++ y .NET; `kvfpga/`: semántica de cada celda (`cells.txt`, de `yosys eval`), la bench contra GHDL (`bench/`, `known-diffs.tsv`) y los casos propios, con sus testbenches y trazas de GHDL: los bloques de la placa (`blocks/`) y el tri-estado (`tristate/`) |
| `hdl/kmila_hw/` | La librería de los bloques de la placa: el paquete VHDL, las cajas negras para yosys y los modelos de simulación ([`docs/BLOQUES.md`](docs/BLOQUES.md)) |
| `firmware/` | PlatformIO: firmware de la placa (ESP32: el puente y la FPGA en la placa) y sus bibliotecas de lógica pura (`kmila_proto`, `kmila_clock`, `kmila_inputs`, `kmila_display`, `kmila_pins`, `kmila_link`, `kmila_auth`, `kmila_wifi_cfg`, `kmila_fpga`), probadas en la PC |
| `host/` | .NET 10: `Kmila.Hardware.Boards` (el catálogo de placas: `BoardModel`, `BoardCatalog` y sus datos eléctricos, con `boards/*.json` incrustados; solo la BCL, sin paquetes ni código nativo, para la App en Wasm y KmilaCircuits), `Kmila.Hardware` (protocolo, mapas de pines, transporte USB y Wi-Fi, descubrimiento, secretos; `Fpga/`: red, compilador del `.kbit` y carga del núcleo nativo), `Kmila.Hardware.Bridge` (puente con el motor), `kmila-board` (herramienta), `Kmila.Hardware.Oracle` (solo desarrollo y CI: GHDL y yosys), pruebas |
| `tools/` | `bench-all.sh` (la medición HW0 sobre todas las prácticas), `baud-soak.sh` y `wifi-soak.sh` (el enlace bajo carga), `fpga-bench.sh` y `fpga-board-bench.sh` (la FPGA virtual en la PC y en la placa), `firmware-tests.sh`, `oracle.sh` (el oráculo de la FPGA virtual en un contenedor con GHDL 6 y yosys) e `install-cli.sh` ([`docs/MEDICIONES.md`](docs/MEDICIONES.md)) |
| `core/` | Núcleo C++11 de la FPGA virtual (`kvfpga`): sin memoria dinámica ni dependencias, el mismo código en la PC (librería nativa, CMake) y en la ESP32 |

## Dependencias
El producto no lleva dependencias de terceros: firmware y protocolo propios; en la PC solo `System.IO.Ports`
(Microsoft). GHDL y yosys solo en CI/desarrollo, nunca en el producto. El núcleo nativo del host se compila con CMake y
un compilador de C++; si faltan, la compilación sigue con un aviso que dice qué instalar, y la FPGA virtual y sus
pruebas dicen que falta el núcleo.

## Compilar y probar
Los proyectos de `host/` referencian `Kmila.Shared` y el motor como hermanos (`../App/Kmila`, `../Interpreter`, …),
igual que SimulatorBench. Lee esos repos desde un árbol propio (regla 37), nunca desde el árbol de otro agente.

```bash
cd host
dotnet build -c Release -p:TargetFrameworks=net10.0
dotnet test  -c Release -p:TargetFrameworks=net10.0

cd ../firmware
pio test -e native          # protocolo (contra conformance/), reloj, entradas, display y pines, en la PC
pio run  -e esp32dev_debug  # firmware de puente, variante debug
pio run  -e esp32dev_raw    # variante raw
```

**Prueba con la placa real, sin nadie junto a ella.** `Esp32HardwareTests` corre el contador en una ESP32 DevKit con el
firmware de puente y presiona BOOT por la línea DTR del puente USB (como esptool: DTR activo con RTS suelto baja GPIO0
sin reiniciar el chip). Solo corre si `KMILA_HW_PORT` nombra el puerto; si no, se omite y dice por qué:

```bash
KMILA_HW_PORT=/dev/ttyUSB0 dotnet test -c Release -p:TargetFrameworks=net10.0 --filter Category=Hardware
```

`Esp32ClockHardwareTests` agrega el reloj de la placa y los displays en la placa real:
- el temporizador a 50 Hz, 2 kHz y 10 kHz;
- BOOT como reloj, paso a paso, y como reset;
- el `Contador_9999` leído de los pads, sin display.

`Esp32LinkHardwareTests` lleva lo mismo por Wi-Fi (`KMILA_HW_WIFI=kmila-<id>`): el contador a 50 Hz, 2 kHz y 10 kHz,
clave desconocida, sesión ocupada, reinicio y caída del Wi-Fi a media corrida. La red propia de la placa tiene su propia
categoría (`HardwareAp`, Linux con NetworkManager).

Cómo operar el banco del homelab: [`docs/BANCO.md`](docs/BANCO.md).

**Una corrida con el reloj de la placa:**

```bash
kmila-board run --design designs/contador_9999.vhdl --map maps/contador_9999-esp32.json --port /dev/ttyUSB0 --seconds 20
```

El mapa pide 50 Hz, y el resumen da la escala frente a los 50 MHz de la tarjeta original del diseño.

## Uso (M-Puente)
```bash
kmila-board boards                                   # placas del catálogo
kmila-board find                                     # placas conectadas: por Wi-Fi (mDNS) y puertos USB
kmila-board hello --port /dev/ttyUSB0                # saludo: versión, variante y placa
kmila-board run --design designs/contador.vhdl \
                --map maps/contador-esp32.json --port /dev/ttyUSB0
kmila-board bench --design designs/contador.vhdl --seconds 5   # tiempo real del motor (HW0)
```

**Por Wi-Fi.** Una vez por USB: unir la placa a la red (la contraseña se pide oculta) y emparejar esta PC (la clave va
al almacén de secretos del sistema). Después, la placa se usa por su nombre desde cualquier PC emparejada:

```bash
kmila-board wifi setup --port /dev/ttyUSB0 --ssid MI-RED    # o: wifi ap --port … (la placa crea su propia red)
kmila-board wifi pair  --port /dev/ttyUSB0 --name mi-pc
kmila-board run --design designs/contador.vhdl --map maps/contador-esp32.json --board kmila-a1b2c3
```

Cada trama por Wi-Fi va firmada; ver [`docs/SEGURIDAD.md`](docs/SEGURIDAD.md).

## Uso (M-FPGA-placa)
El diseño corre **en la placa**, sin Kmila ni PC: la red sintetizada del VHDL/Verilog (GHDL + yosys) se compila a un
`.kbit` con los pines de la placa y se carga una vez. Persiste al apagarla y, con el arranque automático, corre al
encenderla. Kmila no se queda con la placa (D-HW29): solo usa el USB, la sesión por Wi-Fi si se configuró y su espacio
en la flash; terminar la sesión no detiene el diseño ni suelta sus pines.

```bash
kmila-board map new --model esp32-devkitc --netlist contador.json --out mapa.json  # bits y bloques; pines por elegir
kmila-board fpga build --netlist contador.json --map maps/counter8-fpga-esp32.json --out contador.kbit
kmila-board fpga load    --kbit contador.kbit --port /dev/ttyUSB0      # o --board kmila-a1b2c3 (Wi-Fi firmado)
kmila-board fpga run     --kbit contador.kbit --port /dev/ttyUSB0      # el reloj del mapa (2 Hz), o --hz F / --fastest
kmila-board fpga watch   --kbit contador.kbit --port /dev/ttyUSB0      # puertos, watches y pads (GPIOn); solo debug
kmila-board fpga autorun --kbit contador.kbit --port /dev/ttyUSB0      # correr al encender (--off lo quita)
kmila-board fpga status  --port /dev/ttyUSB0                           # qué guarda, si corre, ciclos, RAM y flash
kmila-board fpga erase   --port /dev/ttyUSB0                           # la placa vuelve a ser solo el puente
```

- En el mapa, `"pin": "LED"` y `"pin": "BOOT"` nombran el LED y el botón de la placa con su polaridad.
- Mientras corre la FPGA, las órdenes de pines del puente reciben `FPGA_RUNNING`: primero `fpga stop` o `fpga erase`.
- `Esp32FpgaHardwareTests` lo prueba en la placa real ([`docs/BANCO.md`](docs/BANCO.md)); el formato del `.kbit` está
  en [`docs/KVFPGA.md`](docs/KVFPGA.md) y las órdenes, en [`docs/PROTOCOLO.md`](docs/PROTOCOLO.md).

**Los periféricos de la placa desde el HDL (HW-E6, firmware 0.6.0).** El diseño instancia PWM, UART, UDP, ESP-NOW y
BLE como componentes de la librería `kmila_hw` (`use work.kmila_hw.all;`), y el mapa elige sus pines:

```json
"blocks": { "u_uart": { "tx": "GPIO4", "rx": "GPIO4" } }
```

- `kmila-board fpga library --out DIR` escribe la librería: el paquete, las cajas negras para yosys y los modelos para
  simular con Kmila o GHDL.
- `kmila-board fpga sim --block u_uart=loop` corre los bloques en la PC con transportes virtuales (`loop`, `udp:`,
  `air:` y `tcp:`), con la misma lógica de flanco que la placa.
- Kmila se reserva la UART0, el puerto TCP 7269, el UDP 5353 y su red Wi-Fi; lo demás es del diseño. Detalle,
  puertos, tiempos y ejemplos: [`docs/BLOQUES.md`](docs/BLOQUES.md).

**Grabar la corrida de la placa y reproducirla en la PC (HW-E7, firmware 0.7.0).** Lo que llega por la radio, la UART
y los pines no se repite; la grabación lo guarda y la PC vuelve a correr el diseño igual, comprobando salidas y
paquetes:

```sh
kmila-board fpga record --kbit d.kbit --port /dev/ttyUSB0 --fastest --cycles 200000 --out corrida.krec
kmila-board fpga replay --kbit d.kbit --rec corrida.krec --vcd corrida.vcd   # 0 solo si todo coincide
kmila-board fpga sim    --kbit d.kbit --block u_uart=loop --record pc.krec    # grabar también en la PC
```

Qué se graba, el búfer de 16 KB, cuándo se llena y el formato `.krec`: [`docs/GRABACION.md`](docs/GRABACION.md).

**`Z` e `inout` (HW-E10, firmware 0.8.0).** Una salida de tri-estado (`y <= a when oe = '1' else 'Z'`) y un puerto
`inout` corren en la FPGA virtual, en la PC y en la placa, con un enable por bit; la comparación con GHDL compara `Z`.
En el mapa, un `inout` se liga con `"dir": "inout"`, y un pin que el diseño suelta puede llevar `"pull"` (drenaje
abierto con pull-up). El `.kbit` es de formato 4 solo si el diseño tiene un puerto con enable. Semántica y formato:
[`docs/KVFPGA.md`](docs/KVFPGA.md); cableado: [`docs/CABLEADO.md`](docs/CABLEADO.md).

## Plataformas
| Sistema | USB | Wi-Fi | Red propia |
|---|---|---|---|
| Linux | Probado | Probado | Probado (NetworkManager) |
| macOS | Mismo código, sin probar con la placa | Probado | Sin probar |
| Windows | Sin probar | Sin probar | Sin probar |
| Android, iOS | Investigación aparte | Con la App | Con la App |

Detalle, controladores, permisos y dónde vive la clave: [`docs/PLATAFORMAS.md`](docs/PLATAFORMAS.md).
