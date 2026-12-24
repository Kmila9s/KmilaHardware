# Protocolo Kmila ↔ placa, versión 0 (revisión 5, 2026-12-22)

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
- **Revisión 3 (2026-12-21, HW-E5):** la FPGA virtual en la placa: carga del `.kbit` por trozos, corrida, estado,
  arranque automático, borrado y watches (debug). Ver «FPGA en la placa».
- **Revisión 4 (2026-12-21, HW-E6):** los bloques de la placa (PWM, UART, UDP, ESP-NOW y BLE) en el `.kbit` v2. No
  agrega tramas: solo los problemas 15–18 de `FPGA_STATUS_REPLY`. Ver «Bloques de la placa (rev. 4)».
- **Revisión 5 (2026-12-22, HW-E7):** grabar la corrida en la placa para reproducirla en la PC: el byte «grabar» de
  `FPGA_RUN` y `FPGA_RECORD_READ`/`FPGA_RECORD_REPLY`. Ver «Grabación (rev. 5)» y `GRABACION.md`.

Las revisiones 1, 2, 3, 4 y 5 son **aditivas**:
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
| 0x16 | `FPGA_LOAD_BEGIN` | `tamaño:u32, crc32:u32` | `ACK` | 3 |
| 0x17 | `FPGA_LOAD` | `offset:u32, datos:1–246 bytes` | `ACK` | 3 |
| 0x18 | `FPGA_LOAD_END` | — | `ACK` (con `OK`, el `.kbit` quedó guardado) | 3 |
| 0x19 | `FPGA_RUN` | `modo:u8, puerto_reloj:u8, frec_mhz:u32, ciclos:u32` (10 bytes), y en la rev. 5 `grabar:u8` opcional | `ACK` | 3 (5) |
| 0x1A | `FPGA_STOP` | — | `ACK` | 3 |
| 0x1B | `FPGA_STATUS` | — | `FPGA_STATUS_REPLY` | 3 |
| 0x1C | `FPGA_AUTORUN` | `activo:u8` y, si es 1, los 10 bytes de `FPGA_RUN` | `ACK` | 3 |
| 0x1D | `FPGA_ERASE` | — | `ACK` | 3 |
| 0x1E | `FPGA_WATCH` | `n:u8, n × señal:u16` | `FPGA_WATCH_REPLY` | 3, solo debug |
| 0x1F | `FPGA_RECORD_READ` | `desde:u64` | `FPGA_RECORD_REPLY` | 5 |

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
| 0x8C | `FPGA_STATUS_REPLY` | ver «FPGA en la placa» (85 bytes) | 3 |
| 0x8D | `FPGA_WATCH_REPLY` | ver «FPGA en la placa» — **solo variante debug** | 3 |
| 0x8E | `FPGA_RECORD_REPLY` | `estado:u8, ciclos:u64, pendientes:u32, datos:0–237 bytes` — ver «Grabación» | 5 |

Las respuestas `WIFI_SCAN_REPLY`, `WIFI_STATUS_REPLY`, `AUTH_OK`, `FPGA_STATUS_REPLY`, `FPGA_WATCH_REPLY` y
`FPGA_RECORD_REPLY` llevan en `seq` el de la orden que contestan.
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
  - 6: `SET_BAUD` (rev. 2);
  - 7: FPGA en la placa (rev. 3).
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
velocidad USB de vuelta a la de arranque. Lo que termina es lo del puente: una FPGA que corre en la placa
(revisión 3) sigue corriendo con sus pines (D-HW29, «FPGA en la placa»).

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

## FPGA en la placa (rev. 3)
La placa guarda un `.kbit` (`docs/KVFPGA.md`) en su flash y lo corre sola, sin la PC (M-FPGA-placa, V6). **Kmila no
secuestra la placa (D-HW29):** la FPGA usa solo los pines de su `.kbit`. Terminar la sesión, `BYE` o `RESET` no la
detienen ni le quitan sus pines; solo `FPGA_STOP` y `FPGA_ERASE`. Todas las órdenes viajan por USB y por Wi-Fi
(firmadas) y necesitan sesión.

**Carga:**
1. `FPGA_LOAD_BEGIN` `tamaño:u32, crc32:u32`: el CRC32 (IEEE 802.3, como zlib) es el del archivo entero.
2. `FPGA_LOAD` `offset:u32, datos:1–246 bytes`, en orden: cada trozo empieza donde terminó el anterior. La placa
   contesta un `ACK` por trozo.
3. `FPGA_LOAD_END`, y la placa comprueba:
   - el tamaño y el CRC32;
   - el `.kbit`, con el núcleo (`kvfpga_measure`);
   - que cada pin del `.kbit` exista en la placa, no esté reservado y sirva para su dirección.

Si todo está bien, reemplaza el `.kbit` guardado; si no, el anterior sigue. Con la FPGA corriendo,
`FPGA_LOAD_BEGIN` recibe `FPGA_RUNNING`.

**Corrida:** `FPGA_RUN` `modo:u8, puerto_reloj:u8, frec_mhz:u32, ciclos:u32`.
- **`modo`:**
  - 0, temporizador: la placa genera el reloj en `puerto_reloj` a `frec_mhz` (el rango del saludo);
  - 1, lo más rápido: un ciclo tras otro;
  - 2, libre: sin reloj generado (`puerto_reloj` = 0xFF y `ciclos` = 0). La placa evalúa el diseño continuamente con
    sus entradas; un reloj que llega por un pin es una entrada más.
- **`puerto_reloj`:** el índice de un puerto de entrada de 1 bit del `.kbit`. La PC lo elige con la misma regla que
  `fpga sim` (`ClockPortPolicy`).
- **`ciclos`:** la FPGA se detiene sola después de tantos ciclos (0: sin límite). Con el modo 1 es la corrida paso a
  paso de las pruebas.
- **Pines:** la FPGA toma los de su `.kbit`, las entradas con su pull y las salidas con su polaridad.
  - Un pin que ya usa el puente (`CONFIG_PIN`, el reloj o un display) da `PIN_IN_USE`.
  - Mientras corre, `CONFIG_PIN`, `WRITE`, `CLOCK_START` y las órdenes de displays reciben `FPGA_RUNNING`.

**Las demás órdenes:**
- **`FPGA_STOP`:** detiene la FPGA y devuelve sus pines a entrada. El `.kbit` sigue guardado y los valores quedan
  para `FPGA_WATCH`.
- **`FPGA_AUTORUN`** `activo:u8` y, si es 1, los 10 bytes de `FPGA_RUN`: al encender, la placa corre el `.kbit`
  guardado con esos parámetros, sin sesión.
  - Queda ligado al CRC32 del `.kbit` guardado: cargar otro lo deja sin efecto hasta volver a darlo (el estado lo dice).
- **`FPGA_ERASE`:** detiene la FPGA y borra el `.kbit` y el arranque automático; la placa vuelve a ser solo puente.

**Estado:** `FPGA_STATUS` → `FPGA_STATUS_REPLY`, con 85 bytes:
`estado:u8, tamaño:u32, crc32:u32, ciclos:u64, corrida:10 bytes, autorun:u8, puertos:u16, watches:u16, arena:u32,
heap_libre:u32, heap_bloque:u32, espacio:u32, problema:u8, esperado:u32, obtenido:u32, error_nucleo:7 × u32`.
- **`estado`:** 0, vacía (sin `.kbit`); 1, detenida (con `.kbit`); 2, corriendo.
- **`ciclos`:** los de la corrida actual o de la última; en el modo libre, las veces que cambió una entrada.
- **`corrida`:** los 10 bytes de `FPGA_RUN` de esa corrida; diez ceros si el diseño aún no ha corrido.
- **`autorun`:** 0, apagado; 1, para este `.kbit`; 2, dado para otro `.kbit` (sin efecto).
- **Memoria:**
  - `arena`: bytes del diseño abierto (0 si no hay);
  - `heap_libre` y `heap_bloque`: memoria libre y su bloque más grande;
  - `espacio`: los bytes que caben para un `.kbit` en la flash.
- **`problema`:** el de la última orden de la FPGA que falló, o el de la corrida que se detuvo sola (también el
  arranque automático sin sesión). Cada orden nueva de la FPGA, salvo `FPGA_STATUS` y `FPGA_STOP`, empieza sin
  problema.
  - La PC lo pide al recibir un `ACK` de error y arma el mensaje.
  - `error_nucleo` es el `kvfpga_error` cuando lo dio el núcleo: código, sección, índice, campo, operación, esperado y
    obtenido.

| Problema | Qué pasó | `esperado` / `obtenido` |
|---|---|---|
| 0 | Ninguno | |
| 1 | Trozo fuera de orden | el offset que la placa esperaba / el del trozo |
| 2 | `FPGA_LOAD` o `FPGA_LOAD_END` sin `FPGA_LOAD_BEGIN` | |
| 3 | Carga incompleta | el tamaño anunciado / los bytes recibidos |
| 4 | CRC32 distinto | el anunciado / el calculado |
| 5 | El núcleo rechazó el `.kbit` | ver `error_nucleo` |
| 6 | No cabe en la flash | el espacio / el tamaño |
| 7 | No cabe en la RAM | el bloque libre más grande / los bytes que necesita (imagen + arena) |
| 8 | La flash falló al escribir o leer | los bytes pedidos / los que se escribieron o leyeron |
| 9 | No hay `.kbit` guardado | |
| 10 | Pin no permitido en esta placa (un pin con enable, también como salida) | el índice del pin en el `.kbit` / su GPIO |
| 11 | El puerto de reloj no es una entrada de 1 bit | el número de puertos / el índice dado |
| 12 | Pin en uso por el puente | el índice del pin en el `.kbit` / su GPIO |
| 13 | La respuesta de `FPGA_WATCH` no cabe en una trama | 250 / los bytes que haría falta |
| 14 | El núcleo falló al correr (la FPGA se detuvo) | ver `error_nucleo` (por ejemplo, una oscilación) |
| 15 | Un diseño con bloques sin reloj (modo libre, D-HW31) | el número de bloques / 0 |
| 16 | Pin de un bloque no permitido en su papel, o ya de otro puerto o bloque | el bloque / su GPIO |
| 17 | El driver de un bloque no arrancó | el bloque / el `esp_err_t` |
| 18 | Pin de un bloque en uso por el puente | el bloque / su GPIO |

El `ACK` de la orden que falla según el problema:

| Problemas | `ACK` |
|---|---|
| 1–5 y 14 | `BITSTREAM_BAD` |
| 6 y 7 | `BITSTREAM_TOO_BIG` |
| 8 | `FPGA_STORAGE` |
| 9 | `FPGA_EMPTY` |
| 10 y 16 | `PIN_NOT_ALLOWED` |
| 11, 13 y 15 | `BAD_ARGUMENT` |
| 12 y 18 | `PIN_IN_USE` |
| 17 | `NOT_SUPPORTED` |

**Watches (solo debug):** `FPGA_WATCH` `n:u8, n × señal:u16` → `FPGA_WATCH_REPLY`
`ciclos:u64, n:u8, n × (señal:u16, palabras:u8, palabras × u32)`.
- `señal` numera los puertos (0…P−1), después los watches (P…P+K−1) y después los pines del `.kbit` (P+K…P+K+N−1),
  en su orden.
  - El valor de un pin es el nivel de su pad, como lo lee la placa: una palabra con el bit 0, 1 = alto, sin la
    polaridad del pin.
  - Con él se ve el cableado de punta a punta: por ejemplo, que el LED de la placa sigue la salida del diseño.
- Todos los valores son del mismo instante, entre dos ciclos.
- Un puerto con enable (firmware 0.8.0) da el vector del puerto: el dato de una salida de tri-estado, o el valor de
  afuera de un `inout`. Si el pin está suelto o manejado se ve en el pad de su pin.
- En la variante raw, `NOT_SUPPORTED`; sin un diseño abierto desde el arranque o la última carga, `FPGA_EMPTY`.

## Bloques de la placa (rev. 4)
Firmware 0.6.0 (HW-E6, `docs/BLOQUES.md`). Un `.kbit` con bloques es de formato 2 (`docs/KVFPGA.md`); uno sin
bloques se sigue escribiendo como formato 1, byte a byte igual, y lo corren también las placas con 0.5.0.
- **Sin tramas nuevas.** Los bloques se cargan y corren con las mismas órdenes de la revisión 3; sus errores son los
  problemas 15–18 de la tabla de «FPGA en la placa».
- **Cómo sabe la PC si la placa los corre:** por la versión del firmware del saludo (`HELLO_REPLY`), no por un bit de
  capacidad. Antes de cargar un `.kbit` con bloques en una placa con un firmware anterior a 0.6.0,
  `BoardSession.FpgaLoadAsync` lo rechaza y dice que se flashee 0.6.0; una placa con 0.5.0 lo rechazaría de todos
  modos (`BITSTREAM_BAD`, problema 5: su núcleo solo lee el formato 1), pero sin decir por qué.
- **Lo que Kmila se reserva** (D-HW34): la UART0, el puerto TCP 7269, el UDP 5353 (mDNS) y la red Wi-Fi que
  administra. Un bloque que los pide no arranca: problema 17 con el `esp_err_t` del driver (por ejemplo,
  `ESP_ERR_INVALID_ARG` para el puerto UDP 7269) o 16 para un pin reservado.
- **La sesión no se detiene con los bloques:** el flanco de la FPGA solo toca colas; la radio y los drivers corren en
  sus propias tareas (`ARQUITECTURA.md`).

## Pines con enable (firmware 0.8.0, HW-E10)
Un `.kbit` con una salida de tri-estado o un `inout` es de formato 4 (`docs/KVFPGA.md`); uno sin ellos sigue en el 1 o
el 2, byte a byte igual. **La revisión del protocolo no cambia:** no hay tramas nuevas.
- **Cómo sabe la PC si la placa los maneja:** por la versión del firmware del saludo (≥ 0.8.0), como con los bloques.
  Antes de cargar un formato 4 en una placa con un firmware anterior, `BoardSession.FpgaLoadAsync` lo rechaza y dice
  que se flashee 0.8.0; una placa con 0.7.x lo rechazaría de todos modos (problema 5, `VERSION`), pero sin decir por
  qué. `BoardConnectionInfo.RunsTriState` lo dice al servicio.
- **Problema 10** también cuando el pin de un puerto con enable no sirve de salida (GPIO34–39 de la ESP32).
- **El pin:** suelto, es una entrada con el pull de su mapa; con enable 1, el nivel va antes que el driver y, al
  soltarlo, el driver se apaga antes que un nivel nuevo (`docs/KVFPGA.md`, «En la placa»). `FPGA_STOP` suelta todos.

## Grabación (rev. 5)
Firmware 0.7.0 (HW-E7, `docs/GRABACION.md`): la placa graba lo que entra al diseño durante una corrida y la PC lo baja
mientras corre, para reproducirla igual con el mismo núcleo. Sirve en debug y en raw, por USB y por Wi-Fi.
- **`FPGA_RUN` con 11 bytes:** el último es «grabar» (1: grabar, 0: no; otro valor, `BAD_ARGUMENT`). Con los 10 de
  siempre no graba, y los vectores de la revisión 3 siguen válidos.
- **`FPGA_RECORD_READ` `desde:u64`:** el byte del flujo desde el que la PC lee: cuántos ya tiene.
  - La placa libera los anteriores y contesta `FPGA_RECORD_REPLY` con los que siguen (hasta 237).
  - Los que envía los guarda hasta la siguiente lectura: si la respuesta se pierde o llega tarde, la PC pide de nuevo
    desde el mismo byte.
  - Un `desde` fuera de lo que guarda (antes de lo liberado o después de lo escrito) recibe `BAD_ARGUMENT`, y la
    variante debug dice el rango en su log.
- **`FPGA_RECORD_REPLY`:**
  - `estado`: 0, ninguna grabación desde el arranque; 1, grabando; 2, terminada (la corrida terminó o se detuvo);
    3, llena (el búfer se llenó y la grabación se detuvo; la corrida sigue);
  - `ciclos`: los de la corrida;
  - `pendientes`: los bytes que quedan después de los que lleva. La PC lee hasta que el estado no es 1 y `pendientes`
    es 0;
  - `datos`: el flujo de registros (`GRABACION.md`, «Registros»).
- **Cómo sabe la PC si la placa graba:** por la versión del firmware del saludo (≥ 0.7.0), como con los bloques en la
  revisión 4. `BoardSession.FpgaRunRecordedAsync` lo rechaza con un firmware anterior y dice que se flashee 0.7.0; un
  firmware anterior contestaría `BAD_LENGTH` al `FPGA_RUN` de 11 bytes.
- **El enlace a 921 600 baudios:** el puente USB del DevKit (CP2102, sin control de flujo) a veces retiene tramas de
  la placa varios segundos o pierde bytes cuando ella envía sin pausa. La lectura por posición lo cubre: la PC pide de
  nuevo y la grabación llega entera (`FpgaRecordingReader`).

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
| 19 | `FPGA_RUNNING` | La FPGA de la placa está corriendo: `FPGA_STOP` primero (o la orden es del puente) | 3 |
| 20 | `BITSTREAM_BAD` | El `.kbit` está mal (orden, CRC, núcleo o pines); el detalle, en `FPGA_STATUS_REPLY` | 3 |
| 21 | `BITSTREAM_TOO_BIG` | El `.kbit` no cabe en la flash o el diseño no cabe en la RAM; el detalle, en el estado | 3 |
| 22 | `FPGA_EMPTY` | No hay `.kbit` guardado, o ningún diseño abierto para `FPGA_WATCH` | 3 |
| 23 | `FPGA_STORAGE` | La flash falló al escribir o leer el `.kbit` | 3 |

La PC traduce cada estado a un mensaje claro con la placa, el puerto del diseño, el pin y qué hacer (regla 25).

## Vectores de conformidad
`conformance/frames.txt`: una trama por línea, `nombre | carga_hex | crc_hex | trama_cobs_hex` (la carga es
`tipo | seq | cuerpo`; la trama COBS incluye el `0x00` final). La prueba de C++ (`pio test -e native`) y la de .NET
(`dotnet test`) leen el mismo archivo. Los vectores de cada revisión se agregan al final: los anteriores no
cambian.

La revisión 5 cambió uno de sus propios vectores antes de publicarse: `fpga_record_read` era sin cuerpo y ahora lleva
`desde:u64` (con `fpga_record_read_from_237` al lado), porque las pruebas con la placa mostraron que una lectura que
libera lo que envía pierde bytes cuando una respuesta no llega. Ningún vector de las revisiones 0–4 cambió.

`conformance/auth.txt` (revisión 2) trae una sesión firmada completa, calculada con `hmac` de Python:
- **`handshake`:** clave, los dos nonces, las dos etiquetas y `Ks`;
- **`tag`:** tramas en los dos sentidos, con su `n`, su firma y los bytes que viajan por TCP.

Los leen la prueba de .NET y la de C++.
