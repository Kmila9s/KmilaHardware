# Grabar la corrida de la placa y reproducirla en la PC (HW-E7)

Un diseño con bloques depende de lo que llega por la radio, la UART y los pines, y eso no se repite. La grabación guarda
lo que entró al diseño en la placa, y la PC lo vuelve a correr igual con el mismo núcleo (`core/`), comprobando que las
salidas y los paquetes enviados coinciden. Si algo falló en la placa, se ve de nuevo en la PC; si la PC no da lo mismo,
dice en qué ciclo se separa.

- **Firmware 0.7.0** (protocolo revisión 5, `PROTOCOLO.md` «Grabación (rev. 5)»). Sirve en debug y en raw.
- **El núcleo lo hace una vez para las dos:** `core/include/kvfpga_record.h` (`kvfpga_recorder_*` y `kvfpga_replay`).
  La placa graba con él; la PC graba (`fpga sim --record`) y reproduce con él (`FpgaRecorder`, `FpgaReplay`).

## Uso
```sh
# En la placa: corre su .kbit grabando y baja la grabación mientras corre (Ctrl-C la detiene y baja el resto).
kmila-board fpga load   --port /dev/ttyUSB0 --kbit uart_probe-esp32.kbit
kmila-board fpga record --port /dev/ttyUSB0 --kbit uart_probe-esp32.kbit --fastest --cycles 200000 --out corrida.krec

# En la PC: la reproduce con el mismo .kbit (o --netlist, como fpga sim); --vcd escribe sus puertos para Surfer o Kmila.
kmila-board fpga replay --kbit uart_probe-esp32.kbit --rec corrida.krec --vcd corrida.vcd

# Grabar también en la PC (sin placa, con los transportes virtuales de fpga sim):
kmila-board fpga sim --kbit uart_probe-esp32.kbit --cycles 20000 --block u_uart=loop --record pc.krec
```
- `fpga record` acepta las opciones de `fpga run` (`--hz`, `--fastest`, `--free`, `--clock`, `--cycles`, `--map`) y
  `--every MS`: la pausa entre lecturas cuando la placa no tiene nada nuevo (50 ms).
- `fpga replay` termina con 0 solo si todo lo reproducido coincide. Informa:
  - los ciclos reproducidos y los checks que coincidieron;
  - cómo terminó la grabación: entera, llena en un ciclo o cortada;
  - o el ciclo donde la reproducción se separa, con lo grabado y lo obtenido.
- El VCD lleva el tiempo real cuando la placa corrió con su temporizador (`--hz`): cada medio periodo en ps. Sin
  temporizador (lo más rápido, libre, o grabada en la PC), una unidad es medio ciclo y el encabezado lo dice.

## Qué se graba (D-HW35)
Lo mínimo que hace la corrida repetible. Con el mismo núcleo, las mismas entradas en los mismos pasos dan el mismo
estado, y todo lo que entra al diseño pasa por dos puntos:
- **Los pines:** los puertos de entrada que cambiaron, ya filtrados (el antirrebote no se graba; cuenta el valor que
  entró al diseño), en el paso en que cambiaron. Entre flancos también: un reset asíncrono actúa ahí. El valor de
  afuera de un `inout` (HW-E10) se graba igual, como un registro Input de su puerto.
- **Los bloques:** cada respuesta de su transporte (`kvfpga_block_io`) en el flanco en que llegó:
  - si un envío se aceptó, con el CRC32 del paquete la primera vez que se ofrece;
  - el paquete recibido, con su origen;
  - los bits de estado, solo cuando cambian.

Para comprobar se graban además:
- el CRC32 de cada paquete que el diseño envía;
- cada `check_every` ciclos (1024 en la placa), el **CRC de las salidas**: el CRC32 acumulado de cada cambio de un
  puerto de salida (o que va a un bloque) después de cada paso, con el ciclo, el paso y el puerto. La reproducción
  calcula el mismo y lo compara. Un puerto con enable (formato 4) cuenta su dato y su enable; las grabaciones de los
  formatos 1 y 2 quedan iguales.

El primer registro dice con qué se grabó:
- el CRC32 del `.kbit` (la PC rechaza reproducir con otro y dice cuál esperaba);
- el puerto del reloj y `check_every`;
- hasta 16 bytes del anfitrión. La placa pone los 10 bytes de `FPGA_RUN` y su versión de firmware; la PC, nada.

No se graba el tiempo real.

> **Privacidad.** Una grabación lleva lo que llegó por radio o por la UART tal cual. No compartas un `.krec` de una
> corrida con datos reales sin revisarlo; las grabaciones de las pruebas solo llevan datos sintéticos.

## Dónde (D-HW36)
- **En la placa**, un búfer en RAM de 16 KB (`KMILA_RECORD_BUFFER`, al compilar) que la PC vacía mientras la corrida
  sigue. Nunca en la flash: escribirla pausa los dos núcleos y rompería el ritmo del reloj.
- **Grabar es opcional:** se pide con el byte «grabar» de `FPGA_RUN`. Sin él, el flanco no paga nada.
- **Si la PC no lo vacía a tiempo, la grabación se detiene; no se sobrescribe.**
  - La corrida sigue.
  - La grabación termina con un registro «llena», con el último ciclo que tiene entero.
  - `fpga record` lo dice y qué hacer: pedir menos ciclos o un reloj más lento.
- La reproducción de una grabación llena llega hasta ese ciclo y lo dice.

**Cuánto cabe.** Depende del diseño (`MEDICIONES.md`, «Grabación»):
- un contador sin bloques graba unos pocos bytes cada 1024 ciclos;
- el PWM con el reloj de la placa (397 a 1000 Hz), unos 9 a 10 bytes por ciclo (medido en HW-E10.1,
  `docs/mediciones/2026-12-25-record1-pwm.md`); lo más rápido, menos de 1 (`MEDICIONES.md`).

Por USB la PC baja unos 10 KB/s a 115 200 baudios, y más a 921 600 (lo que `kmila-board` negocia). Un diseño que graba
más rápido que eso llena el búfer: con su temporizador a una frecuencia menor, cabe entero.

## Leer la grabación de la placa
`FPGA_RECORD_READ` lleva `from`: el byte del flujo desde el que la PC lee, que es cuántos bytes ya tiene.
- La placa libera los anteriores y envía hasta 237 desde `from`.
- Los que envía los guarda hasta la siguiente lectura.
- Una respuesta perdida o retrasada (el puente USB del DevKit, a 921 600 baudios, a veces retiene tramas varios
  segundos o pierde bytes; NOTAS, «enlace a 921 600») se pide de nuevo desde el mismo byte: la grabación llega entera.
- `FpgaRecordingReader` (host) pide de nuevo tras 400 ms, hasta 5 veces. `fpga record` dice al final cuántas tramas
  llegaron dañadas o tarde y cuántas lecturas se repitieron.
- La App y kmila-mcp graban con `BoardHost.RecordAsync` (HW-E8), sobre el mismo lector; `fpga record` también lo usa.
  Devuelve lo mismo que `fpga record` imprime: el estado y los ciclos finales, los bytes, las lecturas repetidas y las
  tramas apartadas.

## Registros (el flujo)
Cada registro empieza con su tipo (1 byte). Los números van como varint LEB128; las palabras y los CRC, como 4 bytes
little-endian.

| Tipo | Nombre | Campos |
|---|---|---|
| 1 | Begin | `"KREC"`, versión (1), crc_kbit:u32, puerto_reloj + 1 (0: sin reloj), check_every, n, n bytes del anfitrión |
| 2 | Input | puerto, n_palabras, palabras (u32) |
| 3 | PowerUp | — |
| 4 | Rises | n: n pasos alternados que empiezan con un flanco de subida |
| 5 | Falls | n: n pasos alternados que empiezan con un flanco de bajada |
| 6 | Settle | — (entradas que cambiaron entre flancos, o un paso sin reloj) |
| 7 | Send | bloque, banderas (1: aceptado; 2: paquete nuevo, y entonces largo y CRC32 de destino + datos) |
| 8 | Receive | bloque, largo, banderas (1: con origen, y sus 6 bytes), datos |
| 9 | Status | bloque, valor (solo cuando cambia) |
| 10 | Check | ciclos, CRC32 de las salidas |
| 11 | Full | ciclos: el último que la grabación tiene entero |
| 12 | End | ciclos |

- Los pasos alternados se guardan como tramos (Rises/Falls con su cuenta) hasta que otro registro los corta.
- Las respuestas (Send/Receive/Status) pertenecen al último paso del tramo que las precede.
- Un registro se escribe entero o no se escribe.
- El búfer guarda siempre lugar para el registro Full.

## Reproducir
`kvfpga_replay` reinicia el diseño, abre sus bloques con un transporte que devuelve lo grabado y corre los pasos en el
orden de la placa (`FpgaRunner`: entradas, encendido, flancos, asentar). Se detiene con `KVFPGA_E_DIVERGED` y el ciclo
cuando:
- el CRC de las salidas no coincide con un Check (`OUTPUTS`);
- el diseño envía un paquete con otro CRC (`PACKET`), envía cuando no se grabó un envío (`SEND`) o repite uno que se
  grabó aceptado (`RETRY`);
- pide algo que no se grabó (`UNASKED`, `RECEIVE`).

Cada mensaje termina con *keep the .kbit and the .krec, they show a Kmila bug*: la misma entrada en el mismo núcleo
debería dar lo mismo.

## Archivo `.krec` (D-HW37)
- **Encabezado:** `"KREC"`, versión del archivo (1) y 3 bytes en cero.
- **Después, el flujo en trozos, como llegó:** `largo:u32, crc32:u32, bytes`.
- Cada trozo va al sistema al llegar (si el programa o la sesión caen, queda lo bajado hasta ahí) y al disco al menos
  cada segundo y al cerrar (un corte de luz deja lo sincronizado; un trozo a medias se ignora por su largo y su CRC32).
- **Lectura** (`KrecFile.Read`): se detiene en el primer trozo que no está entero (cortado o con otro CRC32), dice en
  qué trozo y byte, y reproduce lo que hay antes.
- Una grabación sin su registro End se reproduce hasta su último registro entero y lo dice («cut»).

## Desviaciones del plan
- **Sin bit de capacidad.** La PC sabe que la placa graba por su versión de firmware (≥ 0.7.0), como con los bloques
  en la revisión 4: el byte de capacidades del saludo ya no tiene bits libres. `BoardSession` rechaza grabar con un
  firmware anterior y dice que se flashee 0.7.0.
- **Sin `ReplayTransport` en C#.** La reproducción es nativa entera (`kvfpga_replay`): el transporte que devuelve lo
  grabado vive en el núcleo, junto a la grabadora, y la PC solo la llama. Así hay una sola implementación.
- **Lectura por posición** (`from` en `FPGA_RECORD_READ`), en lugar de «lo leído se libera». Las pruebas con la placa
  mostraron respuestas perdidas a 921 600 baudios.
