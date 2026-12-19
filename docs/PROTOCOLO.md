# Protocolo Kmila ↔ placa, versión 0 (revisión 2, 2026-12-14)

Transportes:
- **USB serie:** 8N1; arranca a 115 200 baudios (`KMILA_BAUD` en la placa) y la PC puede subir la velocidad con
  `SET_BAUD` (revisión 2).
- **Wi-Fi (revisión 2):** TCP al puerto 7269 de la placa, con las mismas tramas. Antes de cualquier orden, la PC se
  autentica (`AUTH`) y desde ahí cada trama va firmada (ver «Seguridad»).

Todo número multibyte va en little-endian.

**Revisiones.**
- **Revisión 0 (2026-12-12, E1):** pines, saludo, sesión.
- **Revisión 1 (2026-12-13, E2 = HW3):** reloj dictado por la placa, ciclo estampado en las entradas, displays de 7
  segmentos y capacidades en el saludo.
- **Revisión 2 (2026-12-14, HW-E3):** Wi-Fi (TCP), emparejamiento y sesiones firmadas, red propia de la placa,
  velocidad USB negociada.

Las revisiones 1 y 2 son **aditivas**:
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
| 0x0C | `WIFI_SCAN` | — | `WIFI_SCAN_REPLY` | 2, solo USB |
| 0x0D | `WIFI_CONFIG` | ver «Wi-Fi» | `ACK` | 2, solo USB |
| 0x0E | `WIFI_STATUS` | — | `WIFI_STATUS_REPLY` | 2, solo USB |
| 0x0F | `WIFI_FORGET` | — | `ACK` (olvida red, contraseñas y nombre; no las PCs emparejadas) | 2, solo USB |
| 0x10 | `PAIR` | `n:u8, nombre:n bytes (1–16), clave:32` | `ACK` | 2, solo USB |
| 0x11 | `UNPAIR` | `n:u8, nombre:n bytes` (`n` = 0: todas) | `ACK` | 2, solo USB |
| 0x12 | `AUTH` | `nonce_pc:16, etiqueta:32` | `AUTH_OK`, o `ACK AUTH_FAILED`/`BUSY` y la placa cierra | 2, solo TCP |
| 0x13 | `SET_BAUD` | `baudios:u32` | `ACK` (a la velocidad de antes) | 2, solo USB |
| 0x14 | `WIFI_DROP` | `ms:u32` | `ACK`; la placa deja su red ese tiempo | 2, solo USB, solo debug |
| 0x15 | `BYE` | — | `ACK`, y la sesión de ese enlace termina (pines a entrada) sin esperar el límite de silencio | 2 |

Al configurar un pin como entrada (modos 0–2) la placa responde el `ACK` y enseguida un `INPUT` con su nivel actual,
para que el diseño arranque con el valor real. Después manda un `INPUT` por cada flanco (con antirrebote de 5 ms en la
variante debug; sin filtro en la raw).

**Sesión:** durante una corrida la PC manda un `PING` cada segundo. Si la placa no recibe ninguna trama en 3 s
(15 s por Wi-Fi, desde la revisión 2), vuelve todos los pines a entrada, detiene el reloj y apaga los displays: una PC
que se cuelga o se desconecta no deja ningún pin manejado. Por Wi-Fi el margen es mayor porque, con mucho tráfico, la
radio de la ESP32 se detiene algunos segundos y TCP se recupera solo; un cierre de la conexión o `BYE` terminan la
sesión al momento.
Sin sesión (al arrancar, después de un reinicio o de vencer el límite de silencio), la placa contesta toda orden distinta de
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
| 0x89 | `WIFI_SCAN_REPLY` | `vistas:u8, n:u8`, luego `n × (rssi:i8, canal:u8, seguridad:u8, len:u8, ssid:len)` | 2 |
| 0x8A | `WIFI_STATUS_REPLY` | ver «Wi-Fi» | 2 |
| 0x8B | `AUTH_OK` | `etiqueta_placa:32` | 2 |

Las respuestas `WIFI_SCAN_REPLY`, `WIFI_STATUS_REPLY` y `AUTH_OK` llevan en `seq` el de la orden que contestan.
`STATS` (debug) agrega en la revisión 2 `firmas_malas:u32, reconexiones:u32` (24 bytes).

`variante`: 0 raw, 1 debug.

### Capacidades (rev. 1, al final de `HELLO_REPLY`)
`caps:u8, frec_min_mhz:u32, frec_max_mhz:u32, max_displays:u8, max_digitos:u8` (11 bytes).
- `caps`, por bit:
  - 0: reloj por temporizador;
  - 1: reloj por pin;
  - 2: displays;
  - 3: traza de displays (solo debug).
- Las frecuencias van en milihercios: 0.5 Hz = 500.
  - 4: Wi-Fi (rev. 2);
  - 5: red propia (rev. 2);
  - 6: `SET_BAUD` (rev. 2).
- Un `HELLO_REPLY` sin estos 11 bytes (firmware 0.1) no tiene capacidades.

### Saludo de la revisión 2
Después de las capacidades: `baudios_max:u32, enlace:u8` y, si `enlace` tiene el bit 2, `nonce_placa:16`.
- `baudios_max`: la velocidad más alta que acepta `SET_BAUD`.
- `enlace`, por bit:
  - 0: ocupada, otro enlace tiene la sesión (esta PC recibirá `BUSY`);
  - 1: con el bit 0, la sesión es por Wi-Fi (si no, por USB);
  - 2: este enlace es TCP y pide `AUTH`; el saludo trae el desafío de la placa.
- El resto del saludo, después del id de la placa, mide 0 (rev. 0), 11 (rev. 1), 16 (rev. 2 por USB) o 32 bytes
  (rev. 2 por TCP).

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

## Wi-Fi (rev. 2)
**`WIFI_CONFIG`:** `modo:u8, cambia:u8`, luego cuatro textos `n:u8, bytes`: red, contraseña de la red, contraseña de
la red propia y nombre.
- `modo`: 0 apagado, 1 estación (se une a una red), 2 red propia, 3 auto. En auto, si la red no conecta en 20 s, la
  placa crea la propia hasta el siguiente arranque o el siguiente `WIFI_CONFIG`.
- `cambia`, por bit (el modo siempre cambia; un texto vacío con su bit apagado no toca lo guardado):
  - 0: la red y su contraseña;
  - 1: la contraseña de la red propia;
  - 2: el nombre.
- Reglas (las comprueban la PC y la placa; si no se cumplen, `ACK WIFI_BAD_CONFIG`):
  - red: 1 a 32 bytes;
  - contraseña de la red: vacía (red abierta), de 8 a 63 caracteres ASCII imprimibles, o 64 dígitos hexadecimales;
  - contraseña de la red propia: de 8 a 63 caracteres ASCII imprimibles (WPA2);
  - nombre: 1 a 20 caracteres entre a-z, 0-9 y `-`, sin `-` al principio ni al final. La placa se anuncia como
    `kmila-<nombre>.local`; sin nombre, `kmila-<6 hex de su MAC>`;
  - los modos 1 y 3 necesitan una red guardada; el 2, una contraseña de red propia.
- La placa guarda todo en su NVS. Las contraseñas solo llegan por USB y nunca salen de la placa: `WIFI_STATUS` no las
  devuelve.

**`WIFI_STATUS_REPLY`:** `modo:u8, estado:u8, motivo:u8, codigo_idf:u8, rssi:i8, canal:u8, ip:4, puerto:u16,
clientes:u8`, luego los textos `red` y `nombre_mdns` (`n:u8, bytes`) y `emparejadas:u8` con un texto por PC
emparejada (solo el nombre).
- `estado`: 0 apagado, 1 conectando, 2 conectada, 3 sin red (reintenta: 1 s, 2 s… hasta 30 s), 4 red propia activa.
- `motivo` del último fallo:
  - 0 ninguno;
  - 1 no ve la red (la ESP32 solo usa 2.4 GHz);
  - 2 contraseña rechazada;
  - 3 asociación rechazada;
  - 4 sin dirección (DHCP);
  - 5 conexión perdida;
  - 6 otro.
- `codigo_idf` es el motivo crudo del ESP-IDF, para el diagnóstico.
- `clientes`: equipos unidos a la red propia.
- `seguridad` en `WIFI_SCAN_REPLY`: 0 abierta, 1 WEP, 2 WPA, 3 WPA2, 4 WPA/WPA2, 5 WPA2-Enterprise, 6 WPA3,
  7 WPA2/WPA3, 255 otra. Solo aparecen redes de 2.4 GHz. Van las más fuertes que caben en una trama; `vistas` dice
  cuántas vio.

**mDNS:** la placa anuncia `kmila-<nombre>.local` y el servicio `_kmila._tcp` (puerto 7269) con TXT `id` (placa),
`fw` (versión), `var` (raw/debug) y `busy` (0/1).

**Una sesión a la vez:** el enlace que la abre (USB con `HELLO`; TCP con `AUTH_OK`) es su dueño. El otro recibe el
saludo con el bit «ocupada» y `ACK BUSY` en todo lo demás. La sesión termina si el dueño cierra el enlace, si pasan 3 s
sin tramas (15 s por Wi-Fi), si la placa no puede entregarle nada en 15 s, si manda `BYE` o si la placa pierde el Wi-Fi. `WIFI_STATUS` y `WIFI_DROP` por USB se atienden aunque la
sesión sea de otro enlace (leen o son de prueba). Al terminar: pines a entrada, reloj detenido, displays apagados y la
velocidad USB de vuelta a la de arranque.

**Velocidad USB (`SET_BAUD`):**
1. La placa contesta `ACK OK` a la velocidad de antes, vacía su salida y cambia.
2. La PC cambia y manda `PING`.
3. Si la placa no recibe una trama válida en 1 s, vuelve a la velocidad de arranque. La PC, si no recibe `PONG` en
   1 s, también vuelve.
- Velocidades fuera de lo anunciado reciben `BAD_ARGUMENT`.

## Seguridad (rev. 2)
**Emparejar (solo por USB):** la PC genera una clave aleatoria `K` de 32 bytes y la manda con `PAIR` y su nombre.
- La placa guarda hasta 4 PCs; con 4, `PAIRING_FULL`. El mismo nombre reemplaza su clave.
- En la PC, la clave vive en el almacén de secretos del sistema, nunca en archivos.

**Abrir una sesión por TCP:**
1. PC: `HELLO`. Placa: `HELLO_REPLY` con `nonce_placa` (16 bytes aleatorios, nuevos en cada conexión).
2. PC: `AUTH(nonce_pc, etiqueta_pc)` con `etiqueta_pc = HMAC-SHA256(K, "kmila-auth-h" | nonce_placa | nonce_pc)`.
3. La placa busca una clave guardada que dé esa etiqueta, comparando en tiempo constante.
   - Si la encuentra: `AUTH_OK(etiqueta_placa)` con `HMAC-SHA256(K, "kmila-auth-b" | nonce_pc | nonce_placa)`. La PC la
     comprueba: así también sabe que la placa conoce `K`.
   - Si no: `ACK AUTH_FAILED` y cierra. Después de 3 fallos seguidos, espera 1 s antes de atender otro `AUTH`.
4. Clave de la sesión: `Ks = HMAC-SHA256(K, "kmila-session" | nonce_placa | nonce_pc)`.

**Tramas firmadas:** desde `AUTH_OK`, en los dos sentidos, cada trama es
```
[ COBS( tipo | seq | cuerpo | crc | firma:8 ) ] 0x00
```
- `firma = HMAC-SHA256(Ks, dir | n:u32 | tipo seq cuerpo crc)[0..8]`.
- `dir` es `'H'` (0x48) de la PC a la placa y `'B'` (0x42) de la placa a la PC.
- `n` cuenta las tramas firmadas de ese sentido desde 0. No viaja: TCP entrega en orden.
- Una firma que no coincide (trama alterada, inyectada o repetida) termina la sesión.
- Por TCP, antes de `AUTH_OK` todo lo que no sea `HELLO` o `AUTH` recibe `AUTH_REQUIRED`. `WIFI_*`, `PAIR`, `UNPAIR` y
  `SET_BAUD` reciben `USB_ONLY`.

**Lo que esto no cubre:**
- el tráfico no va cifrado: por la red viajan niveles de pines y contadores, nunca contraseñas ni claves;
- quien tenga la placa en la mano puede leer su NVS. `WIFI_FORGET` y `UNPAIR` la borran.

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
| 13 | `BUSY` | Otro enlace (USB o Wi-Fi) tiene la sesión | 2 |
| 14 | `AUTH_REQUIRED` | Por TCP, una orden antes de `AUTH_OK` | 2 |
| 15 | `AUTH_FAILED` | `AUTH` con una clave que la placa no tiene | 2 |
| 16 | `USB_ONLY` | Una orden que solo viaja por USB (Wi-Fi, emparejar, velocidad) | 2 |
| 17 | `WIFI_BAD_CONFIG` | Ajustes de Wi-Fi que no cumplen las reglas de «Wi-Fi» | 2 |
| 18 | `PAIRING_FULL` | La placa ya recuerda 4 PCs | 2 |

La PC traduce cada estado a un mensaje claro con la placa, el puerto del diseño, el pin y qué hacer (regla 25).

## Vectores de conformidad
`conformance/frames.txt`: una trama por línea, `nombre | carga_hex | crc_hex | trama_cobs_hex` (la carga es
`tipo | seq | cuerpo`; la trama COBS incluye el `0x00` final). La prueba de C++ (`pio test -e native`) y la de .NET
(`dotnet test`) leen el mismo archivo. Los vectores de cada revisión se agregan al final: los anteriores no
cambian.

`conformance/auth.txt` (revisión 2) trae una sesión firmada completa, calculada con `hmac` de Python:
- **`handshake`:** clave, los dos nonces, las dos etiquetas y `Ks`;
- **`tag`:** tramas en los dos sentidos, con su `n`, su firma y los bytes que viajan por TCP.

Los leen la prueba de .NET y la de C++.
