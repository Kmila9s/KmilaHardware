# Arquitectura

Decisiones del usuario del 2026-12-12 al 2026-12-14 (D-HW1–D-HW15 en `PLAN_2026-12-12_hardware_y_circuitos.md`; el
reloj de la placa y los displays, en `PLAN_2026-12-13_hw_E2_reloj_de_placa_y_displays.md`; Wi-Fi, seguridad y
plataformas, D-HW16–D-HW22, en `PLAN_2026-12-14_hw_E3_wifi_y_multiplataforma.md`).

## Tres modos
- **M-Puente (E1):** Kmila ejecuta el diseño con su motor; la placa es sus manos, ojos y cuerpo. El firmware de puente
  es genérico: no guarda ningún diseño; si la placa se apaga, no queda programa.
- **M-FPGA-placa (HW-E5):** Kmila compila su propio bitstream (`.kbit`) y lo carga en la placa; persiste al apagarla
  y corre independiente de Kmila (`docs/PROTOCOLO.md`, «FPGA en la placa»).
- **M-FPGA-Kmila (HW-E4):** el mismo núcleo `kvfpga` dentro de Kmila, sin hardware adicional (`docs/KVFPGA.md`).

## Lo que Kmila usa de la placa (D-HW29: Kmila no secuestra la placa)
Kmila usa lo mínimo para cargar y depurar; todo lo demás es del diseño del usuario: pines, LEDs, botones, radio,
temporizadores, PWM y ADC. Lo que Kmila use se declara aquí y, si es un pin, en `reserved` del modelo de tarjeta.

| Recurso (ESP32 DevKit) | Para qué lo usa Kmila | Cuándo |
|---|---|---|
| UART0 (GPIO1/GPIO3) | El USB serie del protocolo | Siempre (reservados en `boards/esp32-devkitc.json`) |
| Wi-Fi (estación o red propia), puerto TCP 7269 y mDNS | La sesión por Wi-Fi | Solo si el usuario la configuró (`wifi join`/`wifi ap`) |
| NVS (espacio `kmila`) | La red, su contraseña, el nombre de la placa y las PCs emparejadas; los reinicios que nadie pidió (fallo, watchdog, caída de voltaje) y la causa del último, que el LOG del saludo dice (`kmila-board hello`) | Desde que se configura el Wi-Fi; los reinicios, desde el primero |
| Partición `spiffs` de fábrica (LittleFS) | El `.kbit` guardado y su arranque automático (D-HW27) | Desde la primera carga |
| Un temporizador de `esp_timer` | El reloj de la placa del puente | Mientras corre |
| Un temporizador de hardware (GPTimer, con su interrupción en el núcleo 1) y una tarea en el núcleo 1 | El reloj y la corrida de la FPGA de la placa: no dependen de la tarea de `esp_timer` del núcleo 0, que comparten el Wi-Fi y mDNS | El temporizador, mientras corre con reloj de la placa; la tarea, desde la primera corrida |
| RAM: el `.kbit` y su arena | El diseño abierto | Mientras hay un diseño abierto |
| Una tarea de E/S en el núcleo 0 (`kmila-blocks`) y las colas de los bloques | Los sockets de UDP y las notificaciones de BLE de los bloques del diseño (HW-E6) | Solo si el diseño tiene bloques, mientras corre |
| Tabla de particiones propia (D-HW33) | `app0` de 2,5 MB (toma el lugar de `app1`) para que quepa BLE; `nvs`, `otadata`, `spiffs` y `coredump` en las mismas direcciones que la de Arduino, así que reflashear no pierde nada | Desde el firmware 0.6.0 |

- **El firmware no usa ningún LED ni pin por su cuenta.** El LED de la placa (GPIO2) y BOOT (GPIO0) son del diseño, y
  un mapa los nombra `LED` y `BOOT`.
- **Terminar una sesión no detiene ni suelta los pines del diseño que corre en la placa.** Solo `FPGA_STOP` y
  `FPGA_ERASE` lo hacen.
- **Los periféricos del diseño son bloques (HW-E6, D-HW30–D-HW34, `docs/BLOQUES.md`):** PWM, UART, UDP, ESP-NOW y
  BLE se usan desde el HDL como componentes. Kmila se reserva solo la UART0, el puerto TCP 7269, el UDP 5353 (mDNS) y
  la red Wi-Fi que administra; un bloque que los pide no arranca y la placa dice por qué (problemas 16 y 17 de
  `PROTOCOLO.md`).

## Los bloques de la placa (HW-E6)
- **La lógica de flanco está una sola vez** (D-HW32): `core/src/kvfpga_blocks.cpp`, en C++ sin memoria dinámica. La usan
  la placa (`firmware/src/fpga.cpp`) y la PC (`NativeBlocks`, `kmila-board fpga sim --block`). Cada anfitrión solo pone
  el transporte: en la placa, los drivers de `firmware/src/blocks.cpp`; en la PC, `loop`, `udp`, `air` o `tcp`.
- **El flanco nunca espera a la radio.** La tarea de la FPGA (núcleo 1) solo toca colas de tamaño fijo; los sockets de
  UDP y las notificaciones de BLE pasan por una tarea de E/S en el núcleo 0, así que la FPGA nunca llama a lwIP ni a
  la pila BLE. Cuando una cola se llena, `tx_ready` baja.
- **BLE usa NimBLE, no Bluedroid.** Bluedroid, el del SDK, toma toda la RAM que dejan el Wi-Fi y Kmila: se probó el
  2026-12-21 y quedaron 888 bytes libres, y después la placa falló. NimBLE pide más o menos la mitad. Se fija su versión
  (`platformio.ini`) y una nueva se prueba primero en la placa. BLE se enciende solo si el diseño lo usa y se apaga al
  parar.
- **ESP-NOW usa el canal de la red de Kmila.** Con el Wi-Fi apagado, enciende la estación sin conectarse
  (`esp_wifi_set_mode`) y la deja como estaba al parar.
- **Al parar, ESP-NOW termina antes su envío en vuelo** (firmware 0.7.1). `esp_now_deinit` con un envío en vuelo
  competía con la tarea de Wi-Fi, que al terminar el envío llamaba al callback que deinit acababa de borrar: un salto a
  0 y un reinicio, más o menos una vez cada 120 paradas en 0.7.0 (core dump del 2026-12-23). Ahora la parada espera a
  que el envío termine, hasta 1 s; tarda unos pocos ms. `Blocks4b` para ESP-NOW 300 veces en pleno envío.
- **El reloj por temporizador deja su turno al puente.** En modo temporizador, la FPGA corre flanco tras flanco mientras
  le toque. Si en una ventana de 4 ms la tarea del puente (`loopTask`, la que atiende el protocolo) no dio ni una
  vuelta, la FPGA cede un tick con `vTaskDelay(1)`.
  - Sin esa regla, a partir de unos 4 kHz la FPGA dejaba sin CPU a la tarea del puente y la placa dejaba de contestar
    (D-HW29). Cada flanco cuesta de 50 a 75 µs cuando despierta del temporizador, contra 9 µs uno tras otro.
  - Con la regla, a 10 kHz el contador da unos 10 000 ciclos/s y el PING máximo se queda en unos 14 ms
    (`MEDICIONES.md`).

## Grabar y reproducir (HW-E7)
- **La grabadora y la reproducción están una sola vez** (`core/src/kvfpga_record.cpp`): la placa graba con ella, y la
  PC graba (`fpga sim --record`) y reproduce (`fpga replay`, `FpgaReplay`) con ella. No hay una copia en C#.
- **Se graba en los dos puntos por donde entra todo al diseño** (D-HW35): las entradas que `FpgaRunner` escribe y las
  respuestas del transporte de cada bloque (`kvfpga_block_io`, envuelto por la grabadora).
- **El flanco no espera a la PC** (D-HW36): la grabadora escribe en un búfer en RAM; si se llena, se detiene y la corrida
  sigue. La tarea del puente lo vacía con `FPGA_RECORD_READ` bajo el mismo candado que la corrida.
- **Leer por posición:** la placa guarda lo enviado hasta la siguiente lectura, porque el enlace USB a 921 600 baudios
  pierde o retiene tramas (`GRABACION.md`).

## El servicio de la placa (HW-E8)
- **Una sola lógica para la CLI, la App y kmila-mcp:** `Service/BoardHost` tiene una conexión a la vez y atiende las
  llamadas en serie. Devuelve datos tipados y nunca escribe en la consola.
  - Ofrece: conectar, cargar, correr, grabar, detener, borrar, estado y watch; el catálogo, la revisión del mapa, los
    tipos de bloque y la librería.
  - `kmila-board fpga …` es una capa delgada encima: lee opciones e imprime en español.
  - La App lo usa a través de su adaptador de `IBoardHost` (cola de la UI, P23).
- **Qué decide el servicio:**
  - el puerto del reloj, por nombre sin distinguir mayúsculas o por la regla del reloj, que la CLI y la App pasan
    como función (`Kmila.Hardware` no referencia Shared);
  - las señales de un watch;
  - que la placa guarde ese mismo `.kbit` (lo dice con los dos CRC32).
  Una petición sin sentido (`BoardRequestException`) dice qué parte falla: modo, Hz, reloj, entrada o señal.
- **La sesión viva:** la placa cierra una sesión tras 3 s sin tramas por USB (vuelve a 115 200 baudios) o 15 s por
  Wi-Fi. Mientras nadie llama, el servicio hace PING al cumplirse `BoardSession.KeepOpenEvery` (1 s) desde lo último que
  llegó a la placa, así que una conexión abierta en la App sigue viva.
- **La conexión que cae:** si la sesión falla (la placa se reinició, el cable, la red), `Connection.Lost` dice por qué
  y `Changed` avisa. La siguiente llamada dice que se perdió y que hay que conectarla de nuevo.
  - `BoardException.Kind` distingue: sin respuesta (se puede reintentar), rechazada y sesión terminada.
- **Funciones del firmware:** `FirmwareFeatures` es la tabla de qué versión trae cada función (bloques 0.6.0,
  grabación 0.7.0); la usan el servicio y los mensajes que piden actualizar el firmware.

## Variantes de firmware
- **debug:** bus de depuración propio (mensajes `LOG` y `STATS`, eco de cada orden); más didáctico; cuesta tiempo de
  la placa.
- **raw:** sin watchers de ningún tipo; solo el bucle de E/S. Un `LOG` o `STATS` nunca sale de una placa raw.

La variante se compila con `-DKMILA_VARIANT_DEBUG=1` o `-DKMILA_VARIANT_DEBUG=0` y la placa la anuncia en su saludo.

## Lo que se sabe de una placa sin tenerla: `Kmila.Hardware.Boards` (HW-E11, HW-E12)
- **Qué tiene:**
  - El catálogo: `BoardModel`, `BoardCatalog` y los datos eléctricos (`BoardElectrical`).
  - Los mapas de pines: `PinMap`, `PinMapDocument` y su validación.
  - Los bloques de la placa: `HardBlocks` y su librería como texto (`HardBlockSources`: el paquete VHDL y las cajas negras
    de yosys, escritos desde `HardBlocks`, y los modelos para simular, incrustados al compilar). Conservan el namespace
    `Kmila.Hardware.Fpga`, para que quien los usa no cambie.
- **Solo usa la BCL:** ni paquetes, ni `System.IO.Ports`, ni el núcleo nativo.
  - Así puede ir donde `Kmila.Hardware` no va: la App en Wasm y el adaptador `Kmila.Circuits.Boards` de KmilaCircuits.
  - `Kmila.Hardware` lo referencia, así que kmila-board, el puente, el oráculo y la App lo ven sin cambiar nada.
  - Una prueba comprueba que no referencie nada fuera de la BCL, y una API que no funciona en un navegador es un error al
    compilarlo (CA1416).
- **Tres formas de leer el catálogo**, con las mismas reglas (`Check()`) y los mismos mensajes, que nombran de dónde
  vino cada ficha:
  - `BoardCatalog.Load(carpeta)`: lo que usa `--boards`;
  - `BoardCatalog.Of(textos)` y `BoardModel.Parse(texto, origen)`: donde no hay disco;
  - `BoardCatalog.BuiltIn`: las fichas de `boards/` incrustadas al compilar (editar una pide recompilar). Una prueba
    comprueba que sean las de la carpeta.
- **Se queda en `Kmila.Hardware`:** lo que habla con una placa o ejecuta un diseño (protocolo, transporte, `BoardHost`, el
  compilador del `.kbit` y el núcleo nativo). También `PullExtensions.ToPinMode`, que traduce un pull al modo del protocolo.

## Una sola implementación por responsabilidad
| Responsabilidad | Dónde |
|---|---|
| Formato de trama (COBS + CRC-16) | `firmware/lib/kmila_proto` (C++) y `host/Kmila.Hardware/Protocol` (C#); el contrato es `docs/PROTOCOLO.md` y los dos lados se prueban contra `conformance/frames.txt` |
| Qué pines puede mover una placa | `boards/<placa>.json` (PC) y la tabla del firmware de esa placa; la PC rechaza antes de enviar y la placa vuelve a comprobar (defensa en profundidad) |
| Simular el diseño | El motor de Kmila, a través de `VisualRunCoordinator` (`Kmila.Shared/Services/VisualRun`), sin modificarlo |
| Reloj de la placa: ventana, esperas, perdidos | `firmware/lib/kmila_clock` (la placa); en la PC, `BoardClockGate` solo decide cuándo escribir los flancos |
| Antirrebote y rebotes | `firmware/lib/kmila_inputs` |
| Barrido de un display de 7 segmentos, persistencia, polaridad | `firmware/lib/kmila_display` (servirá también a M-FPGA-placa); en la PC, `DisplayFeeder` solo lee las salidas como los widgets |
| Qué función usa cada pin de la placa | `firmware/lib/kmila_pins`; en la PC, `PinMapValidator` |
| Leer las salidas del diseño | `OutputSampler` (pines) y `DisplayFeeder` (displays), en el ciclo del motor |
| Enlaces y dueño de la sesión (USB o TCP, uno a la vez) | `firmware/lib/kmila_link` (lógica pura) y `firmware/src/links.cpp`; en la PC, `Transport/` (`SerialLink`, `TcpLink`, `BoardAddress`, `BoardConnector`) sobre un solo `BoardSession` |
| Clave, desafío y firma por trama | `firmware/lib/kmila_auth` (HMAC inyectado; mbedTLS en la placa); en la PC, `Protocol/LinkAuth` y `Protocol/FrameGuard` (solo en TCP) |
| Configuración del Wi-Fi (reglas de red, contraseña, nombre) | `firmware/lib/kmila_wifi_cfg` y `Messages.Wifi`; la placa la aplica en `firmware/src/wifi.cpp` |
| Descubrimiento | `Discovery/MdnsBrowser` (lector mDNS propio, sin dependencias ni `nss-mdns`) |
| Dónde se guarda la clave de la PC | `Secrets/`, elegido en un solo punto (`SecretStores.ForThisSystem()`) |
| Patrones de 7 segmentos (hex/dec) | `SevenSegPatterns` de Kmila (reuso, sin copia) |
| Núcleo de FPGA virtual | `core/` en C/C++ (`kvfpga`): el mismo código en el firmware (`lib_deps = symlink://../core`) y en la librería nativa de la PC (`NativeFpga`) |
| La FPGA en la placa: carga por trozos, corrida, pines del `.kbit`, watches, estado, arranque automático | `firmware/lib/kmila_fpga` (lógica pura, con pruebas nativas); `firmware/src/fpga.cpp` solo pone la flash (LittleFS), la tarea del núcleo 1, el temporizador y los pads; en la PC, `BoardSession.Fpga` y `kmila-board fpga` |
| Leer el catálogo de placas (carpeta, textos o incrustado) | `BoardModel.Parse` y `BoardCatalog.Of`, en `Kmila.Hardware.Boards` |
| Pines del `.kbit` (mapa → sección «Pines») | `Fpga/BoardLink` sobre `PinMap`, `PinMapValidator` y `BoardModel` (los mismos del puente) |
| Escribir un mapa de pines | `PinMapDocument`, en `Kmila.Hardware.Boards`, el único escritor (`kmila-board map new`, la App); lo lee `PinMap.Parse` |
| Qué bloques tiene la placa, sus genéricos, puertos y pines, y su librería VHDL | `HardBlocks` y `HardBlockSources`, en `Kmila.Hardware.Boards`; el núcleo C++ dice lo mismo y una prueba los compara |
| La lógica de la placa para la CLI, la App y kmila-mcp | `Service/BoardHost` (`FpgaRunPlan`, `FpgaPorts`), con la sesión viva; `kmila-board fpga` y la App encima |
| Grabar una corrida y reproducirla | `core/src/kvfpga_record.cpp` (placa y PC); en la PC, `Fpga/FpgaRecorder`, `FpgaReplay`, `KrecFile` y `Transport/FpgaRecordingReader` |

## Flujo de M-Puente
```
diseño.vhdl ──► front-end de Kmila ──► IrDesign ──► VisualRunCoordinator ──OnFrame──► salidas mapeadas
                                                         ▲                                │ (solo cambios)
                                                    WriteInput                            ▼
                                              entradas mapeadas ◄── INPUT ◄── placa ◄── WRITE
```
- Las entradas mapeadas se pasan como `userDrivenPorts`: el reloj automático del modo visual no las toca.
- Las salidas se leen en el ciclo del motor, después de cada tick (`OutputSampler`): cada `WRITE` lleva un estado que el
  diseño tuvo de verdad, todos sus bits del mismo tick. Si el enlace se atrasa, el atraso se fusiona en una escritura
  y se cuenta en el resumen.
- Con el reloj de la placa, el atraso que se fusiona es el que pasa de dos ventanas (`OutputSampler.ForBoardClock`): la
  placa nunca va más de una ventana adelante, así que lo que el motor alcanza de golpe después de un retraso del enlace
  (un pico de latencia del Wi-Fi) llega a la placa estado por estado.
- Límite de tiempo real: el motor no corre a la frecuencia de una FPGA. `kmila-board bench` mide cuántos ciclos reales
  por segundo da cada diseño (`docs/MEDICIONES.md`).

## El reloj lo dicta la placa (D-HW12, D-HW13)
La placa decide **cuándo** ocurre cada ciclo del diseño y el motor decide **qué** pasa en él. Por eso las salidas por
ciclo son las mismas que con el reloj de la PC, a cualquier velocidad y aunque la PC se atrase.
- **Fuentes:**
  - el temporizador de la placa (`esp_timer`, de 0.01 Hz a 10 kHz);
  - o los flancos de un pin: un oscilador, o un botón para ir ciclo a ciclo, con antirrebote.
- **Ventana:** la placa nunca va más de `max(1, f × maxLagMs)` ciclos adelante de los que la PC dice haber aplicado
  (`CLOCK_DONE`). Con la ventana llena:
  - el temporizador **espera a la PC**: no se pierde ningún ciclo, baja el paso, y las esperas se cuentan;
  - un pin no puede esperar: los flancos de más se cuentan como **perdidos**.
- **En la PC, `BoardClockGate`, dentro de `OnFrame`:**
  - el puerto de reloj va en `userDrivenPorts`, así que el reloj automático no lo toca;
  - la compuerta escribe un flanco de subida solo si la placa anunció un ciclo que la PC no ha aplicado;
  - usa el mismo espaciado del reloj automático, 8 ticks por medio periodo. Con la placa adelantada, la línea de tiempo
    simulada es exactamente la del modo visual;
  - entre ciclos el motor sigue corriendo, con 1 ms por tick en espera: un reset asíncrono o la lógica combinacional
    reaccionan enseguida, como en una FPGA;
  - el tiempo simulado entre ciclos no es fijo: un diseño con `after` o `wait for` lo nota; uno síncrono no.
- **Entradas con ciclo:** cada `INPUT` lleva los ciclos que la placa había emitido. Una entrada con ciclo c se aplica
  después del ciclo c y estrictamente antes del c + 1, vaya como vaya la PC: la placa la manda antes del `CLOCK` que
  anuncia el c + 1, y la compuerta lee los anuncios antes que las entradas.
- **Al detener:**
  1. la placa para su reloj y manda sus contadores antes del `ACK`;
  2. Kmila aplica lo que se emitió y deja aterrizar el último flanco;
  3. el último estado llega a la placa;
  4. `RESET`.
- **Por omisión** (`kmila-board run` sin `--clock`):
  - la sección `clock` del mapa;
  - si no la hay, la placa genera a 4 Hz el puerto que `ClockPortPolicy` reconoce;
  - con un firmware sin reloj de placa, la PC lo genera y se dice cómo flashear.
  - En `BridgeOptions`, `Clock = null` sigue siendo el reloj de la PC.
- **Escala honesta:** el resumen da la frecuencia que midió la placa y la de su temporizador sin las esperas. Con
  `designHz` también da cuánto tarda aquí un segundo del diseño. El diseño nunca se reescribe.

## Displays de 7 segmentos
- El mapa describe cada display con el mismo vocabulario de los widgets del modo visual: `type`, `config` y
  `bindings` de `seven-seg` y `seven-seg-bank`, copiables tal cual desde un `.kviz`. Además lleva los pines físicos y
  la polaridad del display.
- `DisplayFeeder` lee las salidas como los widgets: orden MSB = a, selección MSB primero, polaridad `anode`/`cathode`,
  hex/dec con `SevenSegPatterns`.
  - En `mux` manda cada cambio de (segmentos, dígitos seleccionados) en orden (`DISPLAY_FEED`).
  - En `raw`/`hex`/`dec` manda los dígitos cuando cambian (`DISPLAY_DIGITS`).
- La placa barre el display con su propio temporizador, por omisión 100 barridos por segundo. Con **persistencia**,
  cada dígito conserva lo último que mostró, así que un diseño multiplexado lento se ve estable.
- Sin display físico, la variante debug lee sus propios pads (`DISPLAY_TRACE`). Las pruebas comprueban el barrido y el
  número que se vería sin nadie junto a la placa. Cableado seguro en `docs/CABLEADO.md`.

## Wi-Fi (D-HW16–D-HW19)
- **El mismo puente por cualquiera de los dos enlaces.** `BoardConnector` abre el USB (y negocia la velocidad) o el TCP
  (y se autentica) y entrega un `BoardSession` sobre un `Stream`; desde ahí, `BridgeRunner` no sabe por dónde va.
- **La placa atiende una sesión a la vez.** El dueño es el enlace que la abrió (USB con `HELLO`, TCP con `AUTH_OK`); el
  otro recibe `BUSY`. Si el dueño se va (cierra, `BYE`, Wi-Fi perdido, o silencio: 3 s por USB, 15 s por Wi-Fi), la placa vuelve a su estado
  seguro: pines a entrada, reloj detenido y en el ciclo 0, displays apagados.
- **Un `HELLO` nuevo por USB termina la sesión USB anterior.** Abrir el puerto ya no reinicia la placa
  (`docs/PLATAFORMAS.md`), así que la placa limpia sola lo que la sesión anterior dejó.
- **Ritmo por Wi-Fi:** `BoardSession.SendSpacing` (5 ms por TCP, 0 por USB) junta los cambios de salida en menos
  paquetes. Sin esa espera, un paquete por estado saturaba la radio de la ESP32.
- **La placa nunca espera a la red.** Cada enlace TCP tiene una cola de 4 KiB que se vacía sin bloquear
  (`send(MSG_DONTWAIT)`); el `WiFiClient::write` del core esperaba hasta 10 s con el búfer lleno, y el bucle dejaba de
  atender el USB y el fin de sesión. Si la cola se llena o no avanza en 15 s, el enlace se cierra y el `LOG` dice por qué.
- **Márgenes por enlace:** 3 s de silencio por USB y 15 s por Wi-Fi, en la placa y en la PC (`BoardSession.UsbTimeout`,
  `WifiTimeout`; `--timeout` los cambia en la PC). Con carga alta (10 kHz) la radio de la ESP32 se detiene varios
  segundos y TCP se recupera solo (banco, 2026-12-18: hasta 9,7 s); con 3 s, esas corridas terminaban.
- **Búferes de recepción del Wi-Fi:** `WiFi.useStaticBuffers(true)`, los 8 del IDF y no los 4 que pone el core: con
  4 y una ventana A-MPDU de 6, un paquete perdido en el aire retenía los siguientes.
- **Ahorro de energía:** la placa lo apaga mientras dura una sesión por Wi-Fi (le quita 50–100 ms a cada ida y vuelta)
  y lo vuelve a encender al terminar.
- **Red propia:** modo `ap` (siempre) o `auto` (si la red guardada no conecta en 20 s). La placa no mezcla estación y
  red propia, para no saltar de canal.
- Seguridad: [`SEGURIDAD.md`](SEGURIDAD.md). Sistemas: [`PLATAFORMAS.md`](PLATAFORMAS.md).

## Seguridad eléctrica
- Todo pin arranca como entrada (alta impedancia); la placa vuelve a entradas al recibir `RESET`, al perder la sesión
  o al arrancar.
- La PC nunca manda a salida un pin que la ficha marca como reservado o solo entrada; la placa lo rechaza otra vez
  (`PIN_NOT_ALLOWED`).

## Lo que no está aquí
El motor, el sintetizador y la UI de Kmila. Lo que esta vertiente necesite de ellos va por las colas de la regla 32
con «Origen: vertiente hardware» (regla 37).
