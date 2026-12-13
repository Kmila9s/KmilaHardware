# Arquitectura

Decisiones del usuario del 2026-12-12 (D-HW1–D-HW11 en `PLAN_2026-12-12_hardware_y_circuitos.md`).

## Tres modos
- **M-Puente (E1):** Kmila ejecuta el diseño con su motor; la placa es sus manos, ojos y cuerpo. El firmware de puente
  es genérico: no guarda ningún diseño; si la placa se apaga, no queda programa.
- **M-FPGA-placa (futuro):** Kmila genera su propio bitstream y lo carga en la placa; persiste al apagarla y corre
  independiente de Kmila.
- **M-FPGA-Kmila (futuro):** el mismo núcleo emulado dentro de Kmila, sin hardware adicional.

## Variantes de firmware
- **debug:** bus de depuración propio (mensajes `LOG` y `STATS`, eco de cada orden); más didáctico; cuesta tiempo de
  la placa.
- **raw:** sin watchers de ningún tipo; solo el bucle de E/S. Un `LOG` o `STATS` nunca sale de una placa raw.

La variante se compila con `-DKMILA_VARIANT_DEBUG=1` o `-DKMILA_VARIANT_DEBUG=0` y la placa la anuncia en su saludo.

## Una sola implementación por responsabilidad
| Responsabilidad | Dónde |
|---|---|
| Formato de trama (COBS + CRC-16) | `firmware/lib/kmila_proto` (C++) y `host/Kmila.Hardware/Protocol` (C#); el contrato es `docs/PROTOCOLO.md` y los dos lados se prueban contra `conformance/frames.txt` |
| Qué pines puede mover una placa | `boards/<placa>.json` (PC) y la tabla del firmware de esa placa; la PC rechaza antes de enviar y la placa vuelve a comprobar (defensa en profundidad) |
| Simular el diseño | El motor de Kmila, a través de `VisualRunCoordinator` (`Kmila.Shared/Services/VisualRun`), sin modificarlo |
| Núcleo de FPGA virtual (futuro) | `core/` en C/C++: firmware, librería nativa de Kmila y Wasm |

## Flujo de M-Puente
```
diseño.vhdl ──► front-end de Kmila ──► IrDesign ──► VisualRunCoordinator ──OnFrame──► salidas mapeadas
                                                         ▲                                │ (solo cambios)
                                                    WriteInput                            ▼
                                              entradas mapeadas ◄── INPUT ◄── placa ◄── WRITE
```
- Las entradas mapeadas se pasan como `userDrivenPorts`: el reloj automático del modo visual no las toca.
- Un puerto de reloj (`clk`, `clock`, …) sin mapa recibe el reloj automático del modo visual (~4 Hz a velocidad
  normal; `--tick-ms` lo cambia).
- Límite de tiempo real: el motor no corre a la frecuencia de una FPGA. `kmila-board bench` mide cuántos ciclos reales
  por segundo da cada diseño (`docs/MEDICIONES.md`).

## Seguridad eléctrica
- Todo pin arranca como entrada (alta impedancia); la placa vuelve a entradas al recibir `RESET`, al perder la sesión
  o al arrancar.
- La PC nunca manda a salida un pin que la ficha marca como reservado o solo entrada; la placa lo rechaza otra vez
  (`PIN_NOT_ALLOWED`).

## Lo que no está aquí
El motor, el sintetizador y la UI de Kmila. Lo que esta vertiente necesite de ellos va por las colas de la regla 32
con «Origen: vertiente hardware» (regla 37).
