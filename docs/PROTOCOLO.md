# Protocolo Kmila ↔ placa, versión 0

Transporte: USB serie, 115 200 baudios, 8N1 (configurable en la placa con `KMILA_BAUD`). Todo número multibyte va
en little-endian.

## Trama
```
[ COBS( tipo:u8 | seq:u8 | cuerpo:0..250 bytes | crc:u16 ) ] 0x00
```
- **COBS** (Consistent Overhead Byte Stuffing) quita los ceros; el `0x00` final separa tramas. Un receptor que pierde
  la sincronía la recupera en el siguiente `0x00`.
- **CRC-16/CCITT-FALSE** (polinomio 0x1021, inicial 0xFFFF, sin reflejar, sin XOR final) sobre `tipo | seq | cuerpo`.
- **seq:** la PC numera sus órdenes; la placa repite el `seq` de la orden en su `ACK`. Los mensajes espontáneos de la
  placa (`INPUT`, `LOG`, `STATS`) llevan su propio contador.
- Tamaño máximo de `tipo..crc`: 254 bytes.

## De la PC a la placa
| Tipo | Nombre | Cuerpo | Respuesta |
|---|---|---|---|
| 0x01 | `HELLO` | `version:u8` (0) | `HELLO_REPLY` (siempre, con la versión de la placa: la PC decide si la habla) |
| 0x02 | `CONFIG_PIN` | `pin:u8, modo:u8, nivel_inicial:u8` | `ACK` |
| 0x03 | `WRITE` | `n:u8`, luego `n × (pin:u8, nivel:u8)` | `ACK` solo si hay error |
| 0x04 | `RESET` | — | `ACK` (todos los pines vuelven a entrada) |
| 0x05 | `PING` | — | `PONG` |

Al configurar un pin como entrada (modos 0–2) la placa responde el `ACK` y enseguida un `INPUT` con su nivel actual,
para que el diseño arranque con el valor real. Después manda un `INPUT` por cada flanco (con antirrebote de 5 ms en la
variante debug; sin filtro en la raw).

**Sesión:** durante una corrida la PC manda un `PING` cada segundo. Si la placa no recibe ninguna trama en 3 s,
vuelve todos los pines a entrada: una PC que se cuelga o se desconecta no deja ningún pin manejado.

`modo`: 0 entrada, 1 entrada con pull-up, 2 entrada con pull-down, 3 salida. `nivel`: 0 o 1 (eléctrico, ya con la
polaridad aplicada por la PC).

## De la placa a la PC
| Tipo | Nombre | Cuerpo |
|---|---|---|
| 0x81 | `HELLO_REPLY` | `version:u8, fw_major:u8, fw_minor:u8, fw_patch:u8, variante:u8, n:u8, placa:n bytes ASCII` |
| 0x82 | `ACK` | `seq_de_la_orden:u8, estado:u8` |
| 0x83 | `INPUT` | `pin:u8, nivel:u8, t_us:u32` (un evento por flanco, con el reloj de la placa) |
| 0x84 | `LOG` | `nivel:u8, n:u8, texto:n bytes UTF-8` — **solo variante debug** |
| 0x85 | `STATS` | `tramas_ok:u32, tramas_crc_mal:u32, escrituras:u32, flancos:u32` — **solo variante debug** |
| 0x86 | `PONG` | — |

`variante`: 0 raw, 1 debug.

## Estados (`ACK.estado`)
| Código | Nombre | Significado |
|---|---|---|
| 0 | `OK` | |
| 1 | `BAD_CRC` | La trama llegó con CRC distinto |
| 2 | `UNKNOWN_TYPE` | Tipo de mensaje desconocido |
| 3 | `BAD_LENGTH` | Cuerpo de largo incorrecto para su tipo |
| 4 | `PIN_NOT_ALLOWED` | La placa no permite ese pin (reservado, inexistente o solo entrada para una salida) |
| 5 | `PIN_NOT_OUTPUT` | `WRITE` a un pin que no está configurado como salida |
| 6 | `VERSION_MISMATCH` | Reservado: en v0 la placa siempre contesta `HELLO_REPLY` y la PC compara las versiones |
| 7 | `BAD_ARGUMENT` | Modo o nivel fuera de rango |

La PC traduce cada estado a un mensaje claro con la placa, el puerto del diseño, el pin y qué hacer (regla 25).

## Vectores de conformidad
`conformance/frames.txt`: una trama por línea, `nombre | carga_hex | crc_hex | trama_cobs_hex` (la carga es
`tipo | seq | cuerpo`; la trama COBS incluye el `0x00` final). La prueba de C++ (`pio test -e native`) y la de .NET
(`dotnet test`) leen el mismo archivo.
