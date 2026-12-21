# Mediciones (HW0): el techo de tiempo real de M-Puente

En M-Puente, Kmila simula el diseño y la placa solo mueve pines, así que la frecuencia de reloj más alta que la placa
puede mostrar es la que el motor da en tiempo real. `kmila-board bench` corre cada diseño en la velocidad libre del modo
visual (`VisualRunCoordinator`, `VisualSpeed.Free`, sin placa) y cuenta ticks y flancos de subida del reloj automático.

## Método
- `tools/bench-all.sh "<kmila-board>" 2 <salida.tsv>`: 2 s por diseño, un proceso por diseño (incluye el arranque del
  JIT; es una medida conservadora).
- Diseños: las 135 soluciones de `Kmila.Shared/wwwroot/Practice` y los 5 de `Tests/baseline/cli-designs` (140). Motor:
  `main` de cada repo al 2026-12-12 (App ea727dd, Interpreter 5e42476, Parser ca776ea).
- Un tick son 10 ns de tiempo simulado (`FrameStepFs`); el reloj automático cambia cada 8 ticks, así que un ciclo de reloj
  son 16 ticks. «Hz» = flancos de subida por segundo de pared. Solo 64 diseños tienen un puerto de reloj que el modo
  visual reconoce; el resto son combinacionales (solo cuentan ticks).
- Datos crudos: `docs/mediciones/2026-12-12-*.tsv` (una línea por diseño; ningún diseño falló).

## Resultados (2026-12-12)
| Máquina | Ticks/s (mediana · mín · máx) | Reloj en Hz (mediana · p10 · mín · máx) |
|---|---|---|
| Mac M1, 8 GB, en reposo | 1 223 208 · 113 624 · 3 110 129 | 52 787 · 21 975 · 7 102 · 94 545 |
| Raspberry Pi 5, 8 GB (homelab .3), **carga ≈ 21 en 4 núcleos** | 114 880 · 20 904 · 534 378 | 3 609 · 2 608 · 1 307 · 13 524 |
| Raspberry Pi 5, 8 GB (homelab .3), **en reposo** (2026-12-13, carga < 1,5 en cada diseño) | 451 643 · 82 292 · 785 342 | 14 200 · 9 650 · 5 143 · 28 388 |

- Mac / Pi con carga (mediana de la razón por diseño): **13,3×**. La Pi estaba ocupada por los runners de CI y los
  contenedores del homelab: esos números son un piso bajo carga, no su capacidad.
- **Pi en reposo (2026-12-13):** `tools/bench-all.sh` esperó a que `load1` bajara de 1,5 antes de cada diseño y anotó
  la carga en el TSV (`docs/mediciones/2026-12-13-pi5-reposo.tsv`; los 140 diseños en reposo, ninguno medido con
  carga). Mac / Pi en reposo: **3,4×** (mediana por diseño); la carga de la Pi la frenaba 4,4×.
  `m1-from-zero/medium/04-counter-4bit` da 10 649 Hz en la Pi en reposo; el más lento con reloj es
  `uart-start-bit` (5,1 kHz).
- Ejemplo: `m1-from-zero/medium/04-counter-4bit` da 21 180 Hz en la Mac.
- Los más lentos con reloj: `traffic_table_fill` (7,1 kHz Mac), `arbiter_rr` (1,3 kHz Pi).

## Qué significa para M-Puente
- Con la Mac, cualquier práctica con reloj corre a **kHz**: mucho más rápido que lo que el ojo ve en un LED (~25 Hz)
  y que lo que un botón produce. Para verlo, el modo visual frena el reloj a ~4 Hz (velocidad normal) y `--tick-ms`
  lo ajusta.
- El cuello real del puente es el enlace serie, no el motor: a 115 200 baudios caben ≈ 1 280 tramas `WRITE` de 1 pin (9 bytes en el cable)
  por segundo; el puente manda solo cambios y una trama por cuadro, y la ida y vuelta medida es 14,9 ms (`hello`).
  Diseños que cambian salidas a más de ~1 kHz reales no se verán fielmente en la placa por M-Puente: eso es lo que
  resolverá M-FPGA-placa (el diseño corre en la placa).
- Con la placa real (ESP32 del homelab, velocidad normal): el contador corrió 452 ticks en 7,7 s, 28 escrituras
  (una por flanco del reloj de ~4 Hz) y 2 lecturas iniciales de entrada; sin errores.

## El reloj de la placa (HW-E2, 2026-12-13)
### Techo de la compuerta (`kmila-board bench --clock fake`)
- Cada diseño con reloj corre 2 s con el reloj automático del modo visual y 2 s con la compuerta del reloj de placa,
  contra una placa en memoria que anunció todos los ciclos (`Announce(uint.MaxValue)`): el costo de la compuerta sin
  esperar a nadie.
- Mac M1 en reposo, las 59 prácticas con reloj de `wt-hw` (`docs/mediciones/2026-12-13-mac-m1-compuerta.tsv`; los 5
  diseños de `cli-designs` no están en el árbol de esta vertiente):

| | Mediana | p10 | Mínimo |
|---|---|---|---|
| Reloj automático (Hz) | 83 209 | | |
| Con compuerta (Hz) | 70 891 | 57 316 | 46 693 (`arbiter_rr`) |
| Compuerta / automático | 0,84 | 0,78 | 0,75 |

- La compuerta cuesta ≈ 16 % (mediana): lee los anuncios y aplica las entradas en cada tick.
- Las cifras del reloj automático difieren de las del 2026-12-12 porque el motor de `main` cambió entre las dos
  mediciones (`wt-hw` al 2026-12-13); la razón se mide en la misma corrida.
- **Pendiente:** la misma medición en la Pi en reposo. Hoy su carga estaba entre 20 y 30 por los runners de CI (ver
  `NOTAS_vertiente_hardware.md`).

### Con la placa real (ESP32 del homelab, Pi → USB → ESP32, Pi con carga ≈ 20)
- `hello`: ida y vuelta de 10,0–10,2 ms con el firmware 0.2.0, debug y raw.

| Corrida | La placa dio | Su temporizador sin las esperas | Ciclos aplicados | Esperas |
|---|---|---|---|---|
| `contador_9999`, 50 Hz, 8 s, display de 4 dígitos | 49,65 Hz | 49,96 Hz | 390 de 390 | 2 (50 ms) |
| `contador`, 10 kHz, 4 s | 2 411 Hz | 9 981 Hz | 9 325 de 9 325 | 111 (2,9 s) |

- **A 10 kHz la PC no alcanza a la placa:**
  - la placa espera y no se pierde ningún ciclo;
  - el paso real baja a 2,4 kHz y el resumen lo dice;
  - las salidas cambian más rápido de lo que caben `WRITE` en el enlace: 8 849 estados se fusionaron, y el resumen
    también lo dice.
- Escala del `Contador_9999`: escrito para 50 MHz, a 50 Hz un segundo del diseño tarda 11,7 días.
- Las pruebas 1–5 de `Esp32ClockHardwareTests` y la de E1 pasaron **5 veces seguidas** con la variante debug. Con la
  variante raw pasaron las pruebas 1–4: la 5 necesita `DISPLAY_TRACE`, que solo existe en debug.

### Velocidad del enlace (`tools/baud-soak.sh`, 2026-12-13)
- Para cada velocidad: firmware debug compilado con `KMILA_BAUD`, y el `contador` con el temporizador a 10 kHz durante
  10 min. El enlace va saturado de `WRITE`. Corrió en el homelab con carga entre 4 y 23.
- La línea `enlace:` del resumen trae los contadores de la placa (`STATS`) y las tramas que descartó la PC.

| Baudios | Ida y vuelta | `WRITE`/s, una por envío | `WRITE`/s, en lotes (60 s) | CRC malos | Esperas de la placa |
|---|---|---|---|---|---|
| 115 200 | 5,7 ms | 71 | 338 | 0 de 59 505 | 3 686 (38,7 s) |
| 460 800 | 5,8 ms | 133 | — | 0 de 100 866 | 1 515 (14,5 s) |
| 921 600 | 3,1 ms | 283 | 1 731 | 0 de 194 333 | 283 (2,9 s) |

- **Ninguna trama con CRC malo** en 30 min, en ningún sentido: la placa no vio ninguna y la PC no descartó ninguna.
- **El límite no eran los baudios, sino un `flush` por trama.** Cada `WRITE` era una transferencia USB, unos 3–14 ms
  en el CP2102.
  - Ahora el puente manda todo lo pendiente en lotes de hasta 512 bytes: 4,8× a 115 200 y 6,1× a 921 600.
  - El firmware lee con un búfer serie de 1 KiB.
- **Propuesta (no aplicada):** 921 600 como velocidad por omisión. Hoy es 115 200: se cambia en el firmware y en
  `SerialLink.DefaultBaud` a la vez, con la decisión del usuario.

## Wi-Fi (HW-E3, 2026-12-18)
Firmware 0.3.0 debug en la ESP32 del banco, en la red Wi-Fi del lugar (2.4 GHz, canal 10, señal entre −36 y −50 dBm).
La Pi (homelab) llega por `wlan0`; la Mac M1 por su Wi-Fi. Las dos, en la misma red que la placa.
`tools/wifi-soak.sh` corre el `contador` con el temporizador de la placa y guarda el resumen de cada corrida; datos crudos
en `docs/mediciones/2026-12-18-*.txt`. Todas las corridas son por Wi-Fi con cada trama firmada.

### Ida y vuelta
| Medición | Valor |
|---|---|
| `PING` firmado por Wi-Fi, en sesión (300 pings, Mac) | p50 20,6 ms · p90 40,4 · p99 132,3 · máx 168,2 |
| ICMP de la Pi a la placa **sin** sesión (ahorro de energía de la placa encendido) | promedio 93 ms (máx 295) |
| ICMP de la Pi a la placa **durante** una sesión (ahorro de energía apagado) | promedio 24 ms (máx 215) |
| ICMP de la Mac al router / de la Pi al router | 3,7 ms / 1,7 ms |
| `PING` firmado en la **red propia** de la placa (50 pings × 6 corridas, Pi) | p50 8,2–10,3 ms · máx 16,8–50,8 |
| `PING` por USB a 921 600 (comparación) | 1,5–2,2 ms |

- La placa apaga el ahorro de energía de su radio mientras dura una sesión por Wi-Fi: la ida y vuelta baja de ~90 a
  ~20 ms. Fuera de sesión lo deja encendido.
- En su propia red la placa está a un salto de la PC, sin el router ni el tráfico del lugar: la mitad de la ida y
  vuelta.

### Ritmo con el reloj de la placa (60 s por ritmo)
| Desde | Pedido | La placa dio | Su temporizador sin esperas | Ciclos aplicados | Esperas a la PC | `WRITE`/s |
|---|---|---|---|---|---|---|
| Pi | 50 Hz | 42,6 Hz | 49,9 Hz | 2 544 de 2 544 | 173 (8,8 s) | 42 |
| Pi | 2 kHz | 762 Hz | 1 985 Hz | 45 603 de 45 603 | 529 (36,9 s) | 754 |
| Pi | 10 kHz | 489 Hz | 9 794 Hz | 28 754 de 28 754 | 239 (55,9 s) | 482 |
| Mac | 50 Hz | 25,7 Hz | 50,0 Hz | 1 535 de 1 535 | 44 (29,1 s) | 26 |
| Mac | 2 kHz | 829 Hz | 1 966 Hz | 49 648 de 49 648 | 480 (34,6 s) | 827 |
| Mac | 10 kHz | 1 043 Hz | 9 771 Hz | 62 429 de 62 429 | 227 (53,4 s) | 1 028 |

- **Por Wi-Fi el techo está entre 500 y 1 000 ciclos por segundo** (una escritura por ciclo del contador), contra 2 000 Hz
  sostenidos por USB a 921 600 (`USB_negotiates_921600…`: 2 000,1 Hz, 0 esperas). La placa nunca pierde un ciclo:
  espera a la PC y el resumen dice cuánto.
- El ritmo varía de una corrida a otra con lo que pasa en la red: desde la Pi, 10 kHz dio menos que 2 kHz; desde la Mac,
  más.
- **A 50 Hz hay esperas largas.** Desde la Pi, 173 esperas (8,8 s en 60 s): la latencia de ~20 ms es una cuarta parte
  de un ciclo. Desde la Mac, 44 esperas que suman 29 s: tropiezos de la radio de varios segundos aun con poco tráfico.
  La sesión no se cortó (el margen de 15 s los cubre), pero en ese rato el diseño se detiene. Por USB, a 50 Hz no
  espera. **El Wi-Fi sirve para ver y probar un diseño; cuando el ritmo importa, el USB.**

### Resistencia (10 min a 2 kHz)
| Desde | Duración | Ciclos aplicados | CRC malos | Firmas malas | Reconexiones de Wi-Fi | Cortes de sesión |
|---|---|---|---|---|---|---|
| Pi | 599,7 s | 426 918 de 426 918 | 0 (de 513 301 tramas desde el arranque) | 0 | 0 | 0 |
| Mac | 600,3 s | 388 690 de 388 690 | 0 | 0 | 0 | 0 |

- Los contadores de tramas de la placa (`STATS`) son desde que arrancó, no por corrida; por eso la fila de la Mac no da
  el total de tramas.

### Lo que se corrigió por estas mediciones
- **La escritura TCP bloqueaba el bucle de la placa** (`WiFiClient::write` espera hasta 10 × 1 s con el búfer de envío
  lleno). Ahora cada enlace tiene su cola sin bloqueo (`ARQUITECTURA.md`).
- **Tropiezos de la radio de varios segundos con carga.** Con `tcpdump`: un segmento retransmitido tres veces sin
  llegar mientras la placa guardaba los siguientes fuera de orden; con más margen, TCP se recuperó solo de un tropiezo de
  9,7 s. Dos cambios: los 8 búferes de recepción del IDF en lugar de los 4 del core, y 15 s de margen por Wi-Fi (3 s por
  USB). Antes de los cambios, las corridas de 2 kHz y 10 kHz se cortaban a los pocos segundos o minutos; después,
  ninguna se cortó.
- **Ritmo de envío de la PC:** las salidas se juntan cada 5 ms por Wi-Fi. Con un paquete por estado (antes), desde la
  Mac: 2 kHz → 188 Hz y 10 kHz → 693 Hz.
- **mDNS:** cuatro consultas en los 2 s de búsqueda. Con dos, en momentos de mucho tráfico la Pi no vio la placa en una
  de cada cuatro búsquedas (29 de 40); la Mac la vio 20 de 20.

## FPGA virtual (HW-E4, 2026-12-20)
El núcleo `kvfpga` corre la red sintetizada (GHDL + yosys, `conformance/kvfpga/bench`) en vez de simular el VHDL. Se
mide contra el intérprete de Kmila (HW0) **en los mismos diseños**: los casos de la bench con red y con una entrada
de un bit con nombre de reloj (la regla de `ClockPortPolicy`, la misma en los dos lados).

### Método
- `tools/fpga-bench.sh "<kmila-board>" 2 1000000 <salida.tsv>`, por caso:
  - el núcleo: `kmila-board fpga sim --kbit … --cycles 1000000 --every 0` (el `.kbit` se compila antes, fuera del
    tiempo), con el reloj subiendo y bajando: dos asentamientos por ciclo, sin escribir en la consola;
  - el intérprete: `kmila-board bench --design … --entity … --seconds 2` (como en HW0: flancos de subida por segundo
    en la velocidad libre del modo visual, con el arranque del JIT).
- `core_over_interpreter` es la razón entre los dos, por caso. Datos crudos: `docs/mediciones/2026-12-20-fpga-*.tsv`.
- Los 65 casos sin reloj (combinacionales) quedan fuera; el script los nombra.

### Resultados
| Máquina | Núcleo, ciclos/s (mediana · p10 · mín · máx) | Intérprete, Hz (mediana) | Núcleo / intérprete (mediana · p10 · mín) |
|---|---|---|---|
| Mac M1, 8 GB, **carga 4–8** (otras sesiones) | 5 455 415 · 3 056 031 · 1 618 289 · 10 463 863 | 84 918 | 70× · 38× · 29× |
| Raspberry Pi 5 (homelab), carga ≤ 1,5 en 59 de 67 casos | 3 251 871 · 1 687 674 · 939 130 · 4 642 717 | 16 652 | 199× · 102× · 59× |

- 67 diseños, ninguno falló. El más lento en el núcleo es `116-7seg-mux` (1,6 M ciclos/s: alterna dos dígitos de
  un display de 7 segmentos); la razón más baja, `103-dff-qbar` (29×), y la más alta, `109-cnt9-marq` (234×).
- La revisión de E4.8 aceleró el núcleo de 2 a 4 veces (`116-7seg-mux` daba 0,47 M ciclos/s): la primera vuelta de
  cada asentamiento ya no reevalúa la lógica cuando solo cambió el reloj, las extensiones de constantes se hacen al
  compilar y el envoltorio de .NET no asigna memoria por ciclo.
- En la Pi, `MAX_LOAD=1.5 IDLE_WAIT=600`: antes de cada caso espera hasta 10 min a que la carga baje de 1,5. Los
  8 primeros casos (`003` a `026`) corrieron con carga 3–6 por los jobs del CI y quedan marcados `busy` en el TSV;
  su razón (mediana 228×) no difiere de la de los 59 en reposo (197×).
- La razón es mayor en la Pi que en la Mac porque el intérprete cae más (85 k → 17 k Hz, ~5×) que el núcleo nativo
  (5,5 M → 3,3 M ciclos/s, ~1,7×). En la Pi el más lento sigue siendo `116-7seg-mux` (0,94 M ciclos/s, 59×) y la
  razón más alta es `122-rom-array-lookup` (602×).
- Para M-FPGA-placa (HW-E5): con millones de ciclos por segundo en la PC, el límite en la ESP32 será su CPU, no el
  formato; se mide en E5.4.

## FPGA en la placa (HW-E5, 2026-12-21)
El mismo núcleo `kvfpga` corre en la ESP32 (firmware 0.5.0, tarea propia en el núcleo 1, tramos de 4 ms con 1 ms
cedido entre uno y otro). Se mide en los mismos 67 diseños de la sección anterior, para ponerlos lado a lado.

### Método
- `tools/fpga-board-bench.sh "<kmila-board>" "--port /dev/ttyUSB0" 2 <salida.tsv>` desde el homelab, por caso:
  - el `.kbit` se compila sin pines (sus entradas quedan en 0, como en `tools/fpga-bench.sh`), se carga y corre lo más
    rápido (`kmila-board fpga speed --seconds 2`);
  - ciclos/s = la diferencia de ciclos de dos `FPGA_STATUS` entre la que pasan 2 s, sin escribir nada en la consola.
- La velocidad de la placa no depende de la carga de la PC: no se espera a que baje.
- Se corrió una vez con el firmware debug y otra con raw. Datos crudos: `docs/mediciones/2026-12-21-fpga-board-*.tsv`.
- El contador de 8 bits con sus 6 pines de verdad (`conformance/kvfpga/board/counter8-esp32.kbit`: 4 salidas, reset
  en BOOT y habilitación): `kmila-board fpga speed --seconds 5 --pings 300`, con 300 PING antes de correr y 300
  mientras corre, por USB desde el homelab y por Wi-Fi firmado desde la Mac.

### Resultados
| Diseños sin pines (67) | Ciclos/s (mediana · p10 · mín · máx) | El núcleo en la Pi 5 / la placa (mediana · mín · máx) |
|---|---|---|
| ESP32, firmware raw | 47 745 · 15 596 · 7 601 · 112 726 | 66× · 36× · 124× |
| ESP32, firmware debug (65 de 67) | 51 939 · 15 792 · 7 796 · 113 936 | — |

- **Debug y raw corren igual** (razón raw/debug: mediana 0,99, entre 0,94 y 1,04): sin pines no hay rebote ni lectura
  de pads, y los watches solo cuestan cuando se piden.
- **Diseños extremos:** el más lento es otra vez `116-7seg-mux` (7,6 k ciclos/s); los más rápidos son
  `003-counter-8bit` y `120-multi-hop-pure` (113 k).
- **Frente al intérprete de Kmila:** la placa es más rápida que el intérprete en la Pi en 59 de los 67 diseños
  (mediana 3,4×). Frente al de la Mac M1 lo es en 17 (mediana 0,61×).
- **Frente al núcleo en la PC:** en la Mac va 111 veces más rápido (mediana), y en la Pi 66.
- **Memoria:**
  - el `.kbit` más grande pesa 4 708 bytes y la arena más grande 704;
  - con un diseño abierto quedan al menos 127 172 bytes libres.
- **Firmware:**
  - raw: 1 084 217 bytes de flash (82,7 % de la ranura de 1,25 MB) y 72 392 de RAM estática;
  - debug: 1 093 481 bytes (83,4 %) y 72 408 de RAM.
- **Fallos en debug:** 2 casos, `024-flipflop-jk` y `158-process-local-ram`, fallaron al abrir la sesión: el cambio a
  921600 baudios no tuvo respuesta. Pasó con el CI del homelab en marcha (carga 6–16) y no se reprodujo después: los dos
  casos corrieron 24 veces cada uno y hubo 50 saludos más, todos sin fallo.

**El contador con sus 6 pines:**

| Enlace | Ciclos/s | PING sin la FPGA (p50 · p99 · máx) | PING con la FPGA corriendo (p50 · p99 · máx) |
|---|---|---|---|
| USB, raw (homelab) | 49 766 | 2,3 · 6,5 · 8,8 ms | 5,0 · 10,0 · 11,9 ms |
| USB, debug (homelab) | 50 315 | 2,2 · 4,9 · 5,3 ms | 5,0 · 7,8 · 7,9 ms |
| Wi-Fi firmado, debug (Mac), 4 corridas | 50 244 | 18,5–21,6 · 86–208 · 174–250 ms | 33,6–35,1 · 163–216 · 225–278 ms (una vez: p99 3 606, máx 10 656) |

- **El costo de escribir los pines:** el mismo contador sin pines da 113 k ciclos/s; con 4 salidas que cambian en cada
  flanco y 2 entradas leídas, unos 50 k.
- **La sesión sigue respondiendo:** mientras el diseño corre, el PING sube unos 3 ms por USB y unos 15 ms por Wi-Fi.
  - La causa: la tarea que atiende el protocolo comparte el núcleo 1 con la FPGA y solo tiene 1 ms de cada 5.
  - Por Wi-Fi pesa más porque cada trama se firma y se verifica en esa misma tarea.
  - Tramos más cortos acercarían el PING al de reposo a cambio de ciclos; se medirá si hace falta.
- **Una pausa de 10,7 s por Wi-Fi:** una vez, en una de 4 corridas, la red dejó de responder hasta 10,7 s sin que la
  placa se reiniciara. Es la misma pausa del Wi-Fi de la ESP32 que se vio en HW-E3 (hasta 9,7 s), y quedó dentro de
  los 15 s de la sesión por Wi-Fi.

### Lo que se corrigió por estas mediciones
- `kmila-board fpga speed --seconds 5` fallaba con «did not acknowledge «stop its FPGA»».
  - La causa: el comando esperaba 5 s en silencio, y la placa cierra la sesión USB a los 3 s sin tramas y vuelve a su
    velocidad por omisión; ninguna respuesta posterior llegaba. El diseño seguía corriendo, como pide D-HW29.
  - El arreglo: `BoardSession.KeepOpenAsync` espera con un PING cada segundo, y lo usan `fpga speed` y
    `fpga watch --every`.
  - Además, si detener el diseño falla tras otro error, el mensaje dice los dos, el primero primero; antes, el del stop
    tapaba la causa.
