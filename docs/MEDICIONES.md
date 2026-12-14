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
