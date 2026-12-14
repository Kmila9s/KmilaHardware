# Protocolo Kmila ↔ placa, versión 0 (revisión 1, 2026-12-13)

Transporte: USB serie, 115 200 baudios, 8N1 (configurable en la placa con `KMILA_BAUD`). Todo número multibyte va
en little-endian.

**Revisiones.**
- **Revisión 0 (2026-12-12, E1):** pines, saludo, sesión.
- **Revisión 1 (2026-12-13, E2 = HW3):** reloj dictado por la placa, ciclo estampado en las entradas, displays de 7
  segmentos y capacidades en el saludo.

La revisión 1 es **aditiva**:
- el marco, los tipos y los cuerpos de la revisión 0 no cambian, y sus vectores siguen válidos;
- el byte de versión del saludo sigue en 0;
- la placa anuncia en su saludo qué sabe hacer (capacidades). Una placa con firmware 0.1, sin capacidades, sigue
  sirviendo con el reloj de la PC, y el host explica qué le falta para lo demás.

El byte de versión solo cambia si un cambio deja de ser compatible.

## Trama
```
[ COBS( tipo:u8 | seq:u8 | cuerpo:0..250 bytes | crc:u16 ) ] 0x00
```
- **COBS** (Consistent Overhead Byte Stuffing) quita los ceros; el `0x00` final separa tramas. Un receptor que pierde
  la sincronía la recupera en el siguiente `0x00`.
- **CRC-16/CCITT-FALSE** (polinomio 0x1021, inicial 0xFFFF, sin reflejar, sin XOR final) sobre `tipo | seq | cuerpo`.
- **seq:** la PC numera sus órdenes; la placa repite el `seq` de la orden en su `ACK`. Los mensajes espontáneos de la
  placa (`INPUT`, `LOG`, `STATS`, `CLOCK`, `DISPLAY_TRACE`) llevan su propio contador.
- Tamaño máximo de `tipo..crc`: 254 bytes.

## De la PC a la placa
| Tipo | Nombre | Cuerpo | Respuesta | Rev. |
|---|---|---|---|---|
| 0x01 | `HELLO` | `version:u8` (0) | `HELLO_REPLY` (siempre, con la versión de la placa: la PC decide si la habla) | 0 |
| 0x02 | `CONFIG_PIN` | `pin:u8, modo:u8, nivel_inicial:u8` | `ACK` | 0 |
| 0x03 | `WRITE` | `n:u8`, luego `n × (pin:u8, nivel:u8)` | `ACK` solo si hay error | 0 |
| 0x04 | `RESET` | — | `ACK` (todos los pines vuelven a entrada; detiene el reloj y apaga los displays) | 0 |
| 0x05 | `PING` | — | `PONG` | 0 |
| 0x06 | `CLOCK_START` | ver «Reloj de la placa» (17 bytes) | `ACK`; con `OK`, enseguida un `CLOCK` | 1 |
| 0x07 | `CLOCK_DONE` | `aplicados:u32` | `ACK` solo si hay error | 1 |
| 0x08 | `CLOCK_STOP` | — | un `CLOCK` final y luego el `ACK` | 1 |
| 0x09 | `DISPLAY_CONFIG` | ver «Displays» (13 + dígitos bytes) | `ACK` | 1 |
| 0x0A | `DISPLAY_DIGITS` | `id:u8, primero:u8, n:u8, segs:n bytes` | `ACK` solo si hay error | 1 |
| 0x0B | `DISPLAY_FEED` | `id:u8, n:u8`, luego `n × (segs:u8, sel:u8)` | `ACK` solo si hay error | 1 |

Al configurar un pin como entrada (modos 0–2) la placa responde el `ACK` y enseguida un `INPUT` con su nivel actual,
para que el diseño arranque con el valor real. Después manda un `INPUT` por cada flanco (con antirrebote de 5 ms en la
variante debug; sin filtro en la raw).

**Sesión:** durante una corrida la PC manda un `PING` cada segundo. Si la placa no recibe ninguna trama en 3 s,
vuelve todos los pines a entrada, detiene el reloj y apaga los displays: una PC que se cuelga o se desconecta no deja
ningún pin manejado.
Sin sesión (al arrancar, después de un reinicio o de vencer los 3 s), la placa contesta toda orden distinta de
`HELLO` con `ACK NO_SESSION`, también un `PING` (revisión 1): así la PC se entera de un reinicio a media corrida
aunque solo esté mandando `PING`. Una placa de la revisión 0 contestaba `PONG` sin sesión.

`modo`: 0 entrada, 1 entrada con pull-up, 2 entrada con pull-down, 3 salida. `nivel`: 0 o 1 (eléctrico, ya con la
polaridad aplicada por la PC).

## De la placa a la PC
| Tipo | Nombre | Cuerpo | Rev. |
|---|---|---|---|
| 0x81 | `HELLO_REPLY` | `version:u8, fw_major:u8, fw_minor:u8, fw_patch:u8, variante:u8, n:u8, placa:n bytes ASCII`; rev. 1 agrega al final las capacidades (abajo) | 0 / 1 |
| 0x82 | `ACK` | `seq_de_la_orden:u8, estado:u8` | 0 |
| 0x83 | `INPUT` | `pin:u8, nivel:u8, t_us:u32`; rev. 1 agrega `ciclo:u32, rebotes:u8` (11 bytes) | 0 / 1 |
| 0x84 | `LOG` | `nivel:u8, n:u8, texto:n bytes UTF-8` — **solo variante debug** | 0 |
| 0x85 | `STATS` | `tramas_ok:u32, tramas_crc_mal:u32, escrituras:u32, flancos:u32` — **solo variante debug** | 0 |
| 0x86 | `PONG` | — | 0 |
| 0x87 | `CLOCK` | `emitidos:u32, t_us:u32, esperas:u32, esperado_us:u32, perdidos:u32, medio_periodo_us:u32` (24 bytes) | 1 |
| 0x88 | `DISPLAY_TRACE` | ver «Displays» — **solo variante debug** | 1 |

`variante`: 0 raw, 1 debug.

### Capacidades (rev. 1, al final de `HELLO_REPLY`)
`caps:u8, frec_min_mhz:u32, frec_max_mhz:u32, max_displays:u8, max_digitos:u8` (11 bytes).
- `caps`, por bit:
  - 0: reloj por temporizador;
  - 1: reloj por pin;
  - 2: displays;
  - 3: traza de displays (solo debug).
- Las frecuencias van en milihercios: 0.5 Hz = 500.
- Un `HELLO_REPLY` sin estos 11 bytes (firmware 0.1) no tiene capacidades.

### `INPUT` en la revisión 1
- `ciclo`: los ciclos que el reloj de la placa había emitido cuando detectó el flanco (0 sin reloj de placa). Con reloj
  de placa, la PC aplica la entrada **después del flanco `ciclo` y antes del flanco `ciclo + 1`**, aunque vaya
  atrasada: la relación entre entradas y ciclos no depende de la velocidad de la PC.
- `rebotes`: cuántas transiciones de más filtró el antirrebote antes de aceptar el nivel (solo debug; la raw manda 0).
- El orden de los mensajes lo garantiza: un `CLOCK` que anuncia `ciclo + 1` siempre sale después del `INPUT`.

## Reloj de la placa (rev. 1)
La placa genera los ciclos del diseño y Kmila avanza exactamente uno por cada ciclo anunciado (decisión D-HW12 del
plan de visión).

`CLOCK_START`: `fuente:u8, frec_mhz:u32, pin:u8, flanco:u8, pull:u8, antirrebote_us:u32, ventana:u32, pin_eco:u8`.
- `fuente`: 0 temporizador, 1 pin.
- `frec_mhz`: frecuencia del temporizador en milihercios (0 con fuente pin). La placa programa el medio periodo entero
  en µs más cercano y lo anuncia en `CLOCK.medio_periodo_us`. La PC informa la frecuencia real, no la pedida.
- `pin`, `flanco` (0 subida, 1 bajada), `pull` (0 ninguno, 1 arriba, 2 abajo) y `antirrebote_us`: fuente pin; `pin` =
  0xFF con temporizador. Con `antirrebote_us = 0` cuenta cada flanco (oscilador). Con más de 0, el nivel debe
  sostenerse ese tiempo (botón).
- `ventana` (≥ 1): cuántos ciclos puede ir la placa delante de la PC. La PC la calcula como
  `max(1, frecuencia × atraso_máximo)`.
- `pin_eco`: un pin de salida que copia el reloj (0xFF ninguno), para verlo en un LED o un osciloscopio.

**Control de flujo.**
- La placa lleva `emitidos` y la PC le devuelve `aplicados` con `CLOCK_DONE`.
- **Temporizador:** si `emitidos − aplicados ≥ ventana`, la placa **espera** a la PC en vez de emitir: no pierde ningún
  ciclo. Cuenta `esperas` y `esperado_us`, y al recibir el `CLOCK_DONE` que libera la ventana emite enseguida y
  vuelve a contar el periodo desde ahí.
- **Pin:** un oscilador o un botón no se pueden detener. Un flanco que llega con la ventana llena se cuenta en
  `perdidos` y no se emite.

**Anuncios.**
- La placa manda `CLOCK` cuando cambia `emitidos`:
  - enseguida si la mitad de la ventana (al menos 1 ciclo) no se ha anunciado: con un reloj lento, en cada ciclo;
  - si no, a lo más uno cada 20 ms. Los valores son acumulados, así que un mensaje cubre muchos ciclos, y el enlace
    queda libre para las salidas (un `CLOCK` ocupa unos 30 bytes);
  - además, uno cada 500 ms mientras corre, y uno final con `CLOCK_STOP`, **antes** de su `ACK`: la PC ya tiene los
    contadores finales cuando le llega el `ACK`.
- La PC devuelve `CLOCK_DONE` con la misma regla: enseguida si la mitad de la ventana no se ha devuelto, si no a lo
  más uno cada 20 ms.
- `t_us` es el reloj de la placa en el momento del anuncio. La frecuencia medida es
  `Δemitidos / Δt_us` (resta sin signo: `t_us` da la vuelta cada 71 min).

**Errores de `CLOCK_START`** (en el `ACK`):
- `BAD_FREQUENCY`: fuera de `frec_min..frec_max` del saludo;
- `PIN_NOT_ALLOWED`, `PIN_IN_USE`, `CLOCK_RUNNING`;
- `BAD_ARGUMENT`: fuente desconocida o ventana 0;
- `NOT_SUPPORTED`: la placa no tiene esa fuente.

**`CLOCK_DONE`** con `aplicados > emitidos` responde `BAD_ARGUMENT`: la PC no puede aplicar ciclos que la placa no dio.

## Displays de 7 segmentos (rev. 1)
**Segmentos, en el orden de `SevenSegPatterns` de Kmila:** bit 0 = a … bit 6 = g, bit 7 = punto decimal. Un 1 es
segmento **encendido** (lógico); la placa aplica la polaridad física.

`DISPLAY_CONFIG`: `id:u8, digitos:u8, flags:u8, refresco_hz:u16, pines_seg:8 bytes (a..g, dp), pines_digito:digitos bytes`.
- `flags`, por bit:
  - 0: segmentos activos en bajo (ánodo común sin transistor);
  - 1: dígitos activos en bajo;
  - 2: persistencia;
  - 3: traza (solo debug).
- `refresco_hz`: barridos completos por segundo (cada dígito se enciende `1/digitos` del tiempo).
- Un pin 0xFF no está cableado. Solo puede serlo el punto decimal, o el único dígito de un display de 1 dígito con su
  común fijo.
- Configurar de nuevo el mismo `id` libera sus pines y lo reemplaza.
- Errores: `PIN_NOT_ALLOWED`, `PIN_IN_USE` (pin del reloj, de otro display o configurado con `CONFIG_PIN`),
  `BAD_ARGUMENT` (dígitos 0 o más de `max_digitos`, refresco fuera de rango, id fuera de rango) y `NOT_SUPPORTED`
  (traza en la raw).

**Alimentación.**
- `DISPLAY_DIGITS` fija los segmentos de `n` dígitos desde `primero` (diseños con un puerto de segmentos por dígito, o
  con un valor que la PC decodifica).
- `DISPLAY_FEED` entrega, en orden, lo que el diseño multiplexado maneja en cada ciclo: `segs` y `sel` (bit d = dígito
  d seleccionado, lógico):
  - **con persistencia**, cada dígito seleccionado guarda esos segmentos (la misma semántica que la persistencia del
    widget `seven-seg-bank` del modo visual): el display se ve estable aunque el diseño barra lento;
  - **sin persistencia**, se ve tal cual lo que el diseño maneja: el barrido en cámara lenta.
- En los dos casos, la placa barre el display físico con su temporizador.

**`DISPLAY_TRACE`** (debug, con el flag 3): `id:u8, t_us:u32, ranura_us:u32, n:u8, n × (pads_digito:u8, pads_seg:u8)`.
- Es una vuelta completa del barrido, leída de los pads (niveles eléctricos reales, bit d / bit s), cada ~200 ms.
- Sirve para comprobar el barrido sin un display conectado y sin nadie junto a la placa.

## Estados (`ACK.estado`)
| Código | Nombre | Significado | Rev. |
|---|---|---|---|
| 0 | `OK` | | 0 |
| 1 | `BAD_CRC` | La trama llegó con CRC distinto | 0 |
| 2 | `UNKNOWN_TYPE` | Tipo de mensaje desconocido | 0 |
| 3 | `BAD_LENGTH` | Cuerpo de largo incorrecto para su tipo | 0 |
| 4 | `PIN_NOT_ALLOWED` | La placa no permite ese pin (reservado, inexistente o solo entrada para una salida) | 0 |
| 5 | `PIN_NOT_OUTPUT` | `WRITE` a un pin que no está configurado como salida | 0 |
| 6 | `VERSION_MISMATCH` | Reservado: la placa siempre contesta `HELLO_REPLY` y la PC compara las versiones | 0 |
| 7 | `BAD_ARGUMENT` | Un argumento fuera de rango (modo, nivel, id, dígitos, ventana, `aplicados`) | 0 |
| 8 | `PIN_IN_USE` | El pin ya lo usa el reloj, un display o `CONFIG_PIN` | 1 |
| 9 | `BAD_FREQUENCY` | Frecuencia fuera del rango que la placa anunció | 1 |
| 10 | `CLOCK_RUNNING` | `CLOCK_START` con el reloj ya corriendo | 1 |
| 11 | `NOT_SUPPORTED` | La placa o su variante no tiene esa función | 1 |
| 12 | `NO_SESSION` | Una orden distinta de `HELLO` sin sesión abierta: la placa se reinició o venció su sesión | 1 |

La PC traduce cada estado a un mensaje claro con la placa, el puerto del diseño, el pin y qué hacer (regla 25).

## Vectores de conformidad
`conformance/frames.txt`: una trama por línea, `nombre | carga_hex | crc_hex | trama_cobs_hex` (la carga es
`tipo | seq | cuerpo`; la trama COBS incluye el `0x00` final). La prueba de C++ (`pio test -e native`) y la de .NET
(`dotnet test`) leen el mismo archivo. Los vectores de la revisión 1 se agregan al final: los de la revisión 0 no
cambian.
