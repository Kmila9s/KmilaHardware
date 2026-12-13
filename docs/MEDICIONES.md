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
