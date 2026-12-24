# FPGA virtual `kvfpga` y «bitstream Kmila» (`.kbit`), versión 1 (HW-E4, 2026-12-20)

El núcleo `kvfpga` ejecuta un diseño **sintetizado**: lo que haría una FPGA con él, no lo que hace el simulador RTL.
Es uno solo, en C++11 sin memoria dinámica (compila igual como C++17), y corre en tres lugares (D-HW8):
- **M-FPGA-Kmila (V3):** librería nativa dentro de Kmila (P/Invoke).
- **M-FPGA-placa (V6):** firmware de la ESP32; el diseño corre solo y persiste (HW-E5).
- **A futuro:** Wasm para el demo y un motor en una FPGA real (P-HW-puente-FPGA); por eso el formato es de tamaño fijo,
  sin punteros y con memorias declaradas (D-HW23).

Decisiones: D-HW23–D-HW28 en `PLAN_2026-12-12_hardware_y_circuitos.md`.

## Flujo
```
VHDL del autor ──ghdl synth --out=verilog──► Verilog ──yosys (script fijo)──► red JSON
red JSON ──YosysJsonSource──► Netlist neutral ──BitstreamCompiler (+ mapa de pines)──► .kbit ──► núcleo kvfpga
```
- GHDL y yosys solo corren en desarrollo y en el CI (D-HW6): `host/Kmila.Hardware.Oracle` (`tools/oracle.sh` y el
  job `kvfpga-oracle`). El producto lee una red ya hecha; a futuro la dará el sintetizador de Kmila
  (`KmilaSynthSource`, HW6), por la misma interfaz `INetlistSource`.

## Red de referencia (script de yosys)
```
read_verilog -lib kmila_hw.v # solo si el diseño instancia un bloque de la placa (HW-E6, hdl/kmila_hw)
read_verilog design.v
hierarchy -check -purge_lib -top <entidad>   # -purge_lib: fuera las cajas negras que el diseño no usa
proc; flatten; opt
memory -nomap -nordff        # memorias como $mem_v2; lecturas asíncronas, sus registros quedan como $dff
opt -full; wreduce
pmuxtree                     # $pmux → árboles de $mux
dffunmap                     # enable y reset síncrono de los FF → $dff + lógica
setundef -undriven -zero     # toda x o z constante, y todo bit sin fuente, vale 0 (D-HW24)
opt_clean -purge; check
write_json design.json
```
Leer la librería de bloques corre la numeración interna de yosys y, con ella, el orden de algunas celdas: por eso se
lee solo para un diseño que usa un bloque, y las redes de la bench quedan iguales. El script vive en
`host/Kmila.Hardware/Fpga/Yosys/YosysScript.cs` (`Default`). Cambiarlo cambia los datos del oráculo: el
job `kvfpga-oracle` falla hasta que se regeneran y se revisa la diferencia.

**Variante para `Z` (HW-E10, D-HW40).** Con el script de arriba, `setundef` cambia por 0 toda constante `z` y
`opt -full` quita la rama `z` de un `$mux`: `y <= a when oe = '1' else 'Z'` quedaba, sin aviso, como una salida que
maneja siempre (`docs/mediciones/2026-12-24-hw-e10-tri-estado.md`). Un diseño cuyo Verilog de GHDL tiene una
constante con `z` (`N'b…z…`, `YosysScript.For`) usa `YosysScript.TriState`: el mismo script con
`tribuf -merge -logic` justo después de `flatten` y sin `setundef -undriven -zero`. Un tri-estado interno se vuelve
lógica; solo quedan los `$tribuf` que llegan a un puerto. La `x` y lo que no tiene fuente siguen valiendo 0, porque
el lector y el compilador ya lo hacen (con su aviso). Un diseño sin `z` usa el script de siempre, así que la bench,
`index.tsv` y su encabezado no cambian.

**Valores iniciales detrás de un alias.** GHDL escribe el valor inicial de una señal cuyo registro está detrás de ella
sobre el alias combinacional (`always @* state = n63; // (isignal)` y `initial state = 2'b10;`), y el `proc` de
yosys borra el `init` de una señal manejada por `always @*`. El registro arrancaría en 0 y no en el valor del VHDL.
`GhdlVerilog.InitialValuesOnRegisters` da ese mismo valor inicial también al registro (`initial n63 = 2'b10;`):
solo toca el Verilog que genera GHDL, nunca el VHDL del autor. Si el alias no se alimenta de un nombre simple, el caso
lo dice en el `detail` de `index.tsv`.

## Semántica de FPGA (D-HW24)
- **Valor inicial:** cada registro arranca en su `init` (el valor inicial del VHDL, si la síntesis lo conservó), o
  en 0. Las memorias arrancan en su `INIT` o en 0.
- **Sin indefinidos:** una `x` en ejecución vale 0: división o módulo entre 0, desplazamiento fuera de rango en
  `$shiftx`, lectura de memoria fuera de rango.
- **Tri-estado e `inout` (HW-E10, D-HW38):** cada bit de un puerto con enable da su dato y su enable; con el enable
  en 0 vale `Z` (el pin queda suelto, como entrada con su pull).
  - Un `inout` además recibe su **valor de afuera**, que escribe quien tenga el pin: la placa lo lee del pad,
    circuitos da su nivel, la comparación con GHDL da el del testbench. El diseño lee, bit a bit,
    `pad = enable ? dato : afuera`: lo mismo que GHDL cuando no hay contención (la contención la modela circuitos).
  - El valor de afuera es 0/1 por bit, como el de un pin real: el núcleo no tiene `Z` ni `X` adentro. Un bit sin nivel
    (suelto y sin pull, o en contención, que GHDL lee como `Z` o `X`) se escribe como 0, con un aviso de quien lo da,
    igual que una entrada que no es 0/1 en la comparación con GHDL; `H` y `L` entran como 1 y 0.
  - Un tri-estado interno se vuelve lógica (`tribuf -logic`, como hacen las herramientas de FPGA).
  - Una `z` constante en un bit de puerto se compila con enable 0. Una `z` en otro lugar vale 0, como una `x`, pero
    con un aviso que da la celda y su lugar en el VHDL.
  - El compilador rechaza un `$tribuf` que no llega a un puerto y dos `$tribuf` sobre un mismo net, con la celda y
    su lugar.
- **Fuera de esta versión, con su causa:** puertos de escritura «anchos» de memoria (`WR_WIDE_CONTINUATION`), lecturas
  de memoria síncronas (no aparecen con `-nordff`). El compilador da el tipo de celda o el parámetro, el nombre del
  net y la entidad.

## Modelo de ejecución
El estado son palabras de 32 bits. Cada **vector** (un puerto, la salida de una celda, un temporal) ocupa
`ceil(ancho/32)` palabras alineadas, con el bit 0 en el bit 0 de su primera palabra; los bits por encima del ancho
valen siempre 0.

Un **asentamiento** (`settle`), después de cambiar entradas:
1. Evalúa el programa combinacional completo, en el orden por niveles que fijó el compilador. En la primera vuelta
   lo hace solo si cambió una entrada que lee alguna instrucción (al abrir se marca qué puertos lee el programa): un
   reloj que solo llega a los FF no cambia nada de lo combinacional, y el ciclo cuesta una evaluación en vez de tres.
2. Aplica lo que actúa por nivel: reset asíncrono de los FF y latches transparentes. Si algo cambió, vuelve a 1.
3. Busca flancos: para cada FF y puerto de escritura de memoria, compara su bit de reloj con el del asentamiento
   anterior, según su polaridad.
4. Si hubo flancos: **todos** capturan su D (o dirección, dato y enable) con los valores de ahora, y después se
   confirman juntos, como en una FPGA (muestreo no bloqueante). Vuelve a 1, porque un FF puede ser el reloj de otro.
5. Si no hubo flancos ni cambios, guarda los relojes y termina.

Más de `KVFPGA_MAX_PASSES` (256) vueltas en un asentamiento es una oscilación (un lazo a través de un latch, un reloj
derivado que no se estabiliza): error `OSCILLATION` con el registro que cambió último. Un contador de rizo de N
flip-flops necesita N + 1 vueltas.

Un **reset de flanco**: si el reset asíncrono de un FF está activo, su flanco de reloj no captura (el reset gana).

**Arranque** (`kvfpga_power_up`): las entradas que se fijan después de abrir (o de `kvfpga_reset`) son sus valores al
encender: se asienta sin tomar flancos, porque un reloj que arranca en 1 no subió. Es lo que hace GHDL en el instante
0 y lo que verá una placa al leer sus pines al arrancar. `kvfpga_reset` vuelve al estado inicial, entradas incluidas.

Los lazos combinacionales sin registro ni latch se rechazan **al compilar**, nombrando las señales del lazo.

**Lazos de palabra.** El compilador ordena vectores enteros, así que una celda cuya salida alimenta *otros* bits de
su propia entrada parece un lazo sin serlo. Pasa, por ejemplo, con el Gray a binario `b(i) = b(i+1) xor g(i)`, que
yosys deja como un solo `$xor` de 3 bits. Antes de ordenar, `BitwiseLoops` busca los grupos de celdas
combinacionales que se alcanzan entre sí (Tarjan) y parte por bit las celdas bit a bit del grupo (`$not $pos $and $or
$xor $xnor $mux` de más de un bit). Si el lazo sigue, es real y se rechaza nombrando el bit de cada celda.

### En la placa (HW-E5, `firmware/lib/kmila_fpga` y `firmware/src/fpga.cpp`)
- **El mismo núcleo** que en la PC (`lib_deps = symlink://../core`): la placa y `NativeFpga` dan los mismos valores
  ciclo a ciclo (`Esp32FpgaHardwareTests` lo comprueba con el LFSR de la bench a 1, 7, 1 000 y 10 000 ciclos).
- **Una tarea propia en el núcleo 1** (prioridad 2) corre el diseño; el protocolo, el Wi-Fi y el reloj del puente
  siguen en su sitio. Lo más rápido, corre rebanadas de 4 ms y cede un tick, así que el bucle del firmware (USB y
  sesión por Wi-Fi) sigue respondiendo.
- **El reloj:**
  - con el temporizador de la placa (`esp_timer`), cada medio periodo es un flanco;
  - lo más rápido, sin esperas;
  - libre, sin reloj: solo se asienta cuando cambia una entrada.
- **Entradas y salidas:**
  - en cada flanco (y, entre flancos, cada tick) se leen los pines de entrada del `.kbit`, con su antirrebote y su
    polaridad;
  - un cambio se asienta enseguida: un reset asíncrono actúa sin esperar flanco;
  - después de cada asentamiento se escriben las salidas que cambiaron.
- **Arranque:** cada corrida empieza desde el encendido del diseño (`kvfpga_reset`). Las salidas reciben su nivel
  antes de volverse salidas, así que un pin no pasa por un valor que el diseño no dio.
- **Pines con enable (firmware 0.8.0, HW-E10):**
  - un pin de un puerto con enable empieza suelto, como entrada con el pull de su mapa;
  - con enable 1 recibe primero su nivel y después se enciende su driver; con enable 0 el driver se apaga antes de
    un nivel nuevo, así que no hay glitch en ningún sentido (`gpio_set_direction`, que conserva el pull);
  - el pin de un `inout` se lee como su valor de afuera, sin antirrebote, solo mientras el diseño lo suelta; mientras
    lo maneja, el diseño lee su propio dato y el valor de afuera queda en el último leído;
  - `FPGA_STOP` suelta todos los pines;
  - `fpga load` rechaza un formato 4 en un firmware anterior a 0.8.0 antes de enviar nada, y dice qué hacer.

## Formato `.kbit` v1
Todo en little-endian; cada sección empieza alineada a 4 bytes. Un diseño con bloques de la placa se escribe en el
formato 2 (ver «Formato 2: bloques de la placa»); uno sin bloques sigue en el 1, byte a byte igual.

### Encabezado (64 bytes)
| Offset | Tamaño | Campo |
|---|---|---|
| 0 | 4 | `KBIT` |
| 4 | 2 | versión del formato (1) |
| 6 | 2 | banderas: reservadas, 0 |
| 8 | 4 | largo total del archivo, en bytes |
| 12 | 4 | CRC32 (IEEE 802.3, como zlib) de los bytes `[16, largo)` |
| 16 | 4 | palabras de estado (W) |
| 20 | 4 | vectores (V) |
| 24 | 4 | instrucciones (I) |
| 28 | 4 | registros: flip-flops y latches (R) |
| 32 | 4 | memorias (M) |
| 36 | 4 | puertos de escritura de memoria (WP) |
| 40 | 4 | palabras de memoria (MW) |
| 44 | 4 | puertos del diseño (P) |
| 48 | 4 | watches (K) |
| 52 | 4 | bytes de nombres (NB) |
| 56 | 4 | pines de placa (PN) |
| 60 | 4 | reservado, 0 (en el formato 4: conductores, D) |

### Secciones, en este orden
| Sección | Entradas | Contenido |
|---|---|---|
| Vectores | V × 8 B | `palabra:u32, ancho:u32` |
| Imagen inicial | W × 4 B | el estado al arrancar (constantes, `init` de registros) |
| Instrucciones | I × 32 B | `op:u8, banderas:u8, 0:u16, y, a, b, c, p0, p1, p2 : u32` |
| Registros | R × 32 B | `disparo (vector), bit_disparo, d, q, banderas, arst (vector), bit_arst, valor_arst (vector)` |
| Memorias | M × 16 B | `ancho:u32, filas:u32, desplazamiento:u32, palabra_inicial:u32` (en el área de memoria) |
| Escrituras | WP × 32 B | `memoria, reloj, bit_reloj, banderas (bit 0 = flanco de subida), en, dirección, dato, 0` |
| Imagen de memoria | MW × 4 B | contenido inicial de todas las memorias |
| Puertos | P × 16 B | `vector, dirección (0 entrada, 1 salida; 3 y 4 en el formato 2; 5 y 6 en el 4), nombre_off, nombre_len` |
| Watches | K × 12 B | `vector, nombre_off, nombre_len`: señales internas a la vista (el firmware debug) |
| Nombres | NB B | UTF-8, sin terminador, rellenado con ceros hasta múltiplo de 4 |
| Pines | PN × 16 B | `puerto, bit, gpio, banderas` (bit 0 activo en bajo, bit 1 pull-up, bit 2 pull-down); solo en un `.kbit` para una placa |

Banderas de un registro: bit 0 = flanco de subida (en un latch: transparente con el disparo en 1); bit 1 = tiene reset
asíncrono; bit 2 = reset activo en alto; bit 3 = es un latch (el disparo es su enable, por nivel).

La imagen se lee en su lugar: debe estar alineada a 4 bytes, y el arena que da quien llama, a 8.

### Pines de placa (`fpga build --map`, HW-E5)
- **El mapa es el del puente** (`maps/*.json`), revisado por el mismo `PinMap.Validate`: cada enlace se vuelve un pin.
  - Lo hace `BoardLink` en `host/Kmila.Hardware/Fpga`.
  - Un reloj que llega por un pin (`"source": "pin"`) es un pin de entrada más; el flanco de bajada se guarda como
    activo en bajo.
  - Un reloj por temporizador no es un pin: lo genera la placa con `FPGA_RUN`.
- **El bit de un puerto cuenta desde el menos significativo**, como en la red: `cout[0]` es el bit de la derecha de un
  vector de VHDL. GHDL normaliza los rangos al sintetizar, así que `(1 to 4)` también cuenta desde la derecha.
- **Partes de la placa por nombre** (D-HW29): `"pin": "LED"` o `"BOOT"`, en el puente y en la FPGA.
  - El nombre viene de `onboard` del modelo de tarjeta, con la polaridad de la parte: el `1` es el LED encendido o el
    botón apretado, y `activeLow` lo invierte.
- **Lo que la FPGA de la placa no hace:**
  - **displays que barre el puente:** el diseño maneja sus segmentos y dígitos como salidas;
  - **el eco del reloj:** se liga una salida del diseño a ese pin.
- **Un `inout` se liga con `"dir": "inout"`** (HW-E10): su pin se maneja mientras el diseño lo habilita y se lee
  siempre, así que pide un GPIO que sirva de entrada y de salida (GPIO34–39 de la ESP32 solo leen y se rechazan).
  Un pin que el diseño suelta (un `inout` o una salida de tri-estado con `"dir": "out"`) acepta `"pull"`: es una
  entrada mientras está suelto (drenaje abierto con pull-up). En una salida que maneja siempre, `"pull"` se rechaza.
  El puente (modo RTL) aún no maneja `Z`: rechaza `"inout"` y pide ligarlo como `in` u `out`, o correrlo en la FPGA
  de la placa.
- **La FPGA solo toca los pines de su `.kbit`** (D-HW29). Una entrada sin pin queda en 0, y `fpga build` las nombra.
- **El firmware revisa cada pin otra vez al cargar:** que exista, que no esté reservado y que sirva para su dirección
  (problema 10 de `FPGA_STATUS_REPLY`); un pin con enable, también para salida.

## Formato 2: bloques de la placa (HW-E6, D-HW31/D-HW32)
- **Cuándo se usa:** `Bitstream.ToBytes` escribe el formato 2 solo si el diseño instancia un bloque de `kmila_hw`
  (`kmila_pwm`, `kmila_uart`, `kmila_udp`, `kmila_espnow`, `kmila_ble`; `docs/BLOQUES.md`). Sin bloques, escribe el
  formato 1.
- **El núcleo lee los dos.** Un firmware anterior a 0.6.0 rechaza el formato 2 con el error `VERSION`, que dice qué
  hacer; el firmware 0.6.0 corre los bloques con sus drivers (`firmware/src/blocks.cpp`) y solo con reloj (problema 15
  en modo libre).
- **Encabezado de 72 bytes:** los 64 del formato 1 (versión 2) y una extensión de 8:

| Offset | Tamaño | Campo |
|---|---|---|
| 64 | 4 | bloques (B) |
| 68 | 4 | parámetros de bloque (BP) |

- **Las secciones empiezan en el byte 72**, en el mismo orden, y después de los pines siguen:

| Sección | Entradas | Contenido |
|---|---|---|
| Bloques | B × 32 B | `tipo_off, tipo_len, nombre_off, nombre_len, primer_puerto, puertos, primer_parámetro, parámetros` |
| Parámetros | BP × 16 B | `nombre_off:u32, nombre_len:u16, clase:u16, a:u32, b:u32` |

- **Clase de un parámetro:**
  - 0, número: `a | b << 32`, con signo;
  - 1, texto: `a` y `b` son su desplazamiento y largo en Nombres;
  - 2, pin: `a` es el GPIO, `b` sus banderas, como en Pines, más el bit 3 (`KVFPGA_PIN_INPUT`): el bloque lee el pin
    (el `rx` de la UART); sin él, lo maneja. El firmware revisa cada pin en su papel (problema 16) y deja pasar los dos
    pines de un mismo bloque en un GPIO (la UART en bucle).
- **El compilador agrega un parámetro `clk` a cada bloque:** el número del puerto de reloj del diseño (D-HW31).
- **Puertos de un bloque:** son puertos de la sección Puertos con dirección 3 o 4, consecutivos, y cada uno pertenece a
  un solo bloque. Su nombre es `instancia.puerto`.
  - **3, del bloque al diseño:** el anfitrión lo escribe con `kvfpga_set_input`.
  - **4, del diseño al bloque:** el anfitrión lo lee.
  - Ningún pin de placa se liga a un puerto de bloque: los pines del bloque van en sus parámetros.
- **El núcleo revisa al abrir:**
  - nombres y textos dentro de Nombres;
  - rangos de puertos y parámetros dentro de su sección y sin traslaparse;
  - que todo puerto con dirección 3 o 4 tenga su bloque;
  - errores `BLOCK_PORT`, `OPERAND` y `NAME`, con el bloque o parámetro y el campo.
- **API:** `kvfpga_block_count`/`kvfpga_block` y `kvfpga_param_count`/`kvfpga_param`. En la PC, `NativeFpga.Blocks`.

### Instrucciones
Los operandos `y`, `a`, `b` y `c` son índices de vector. Salvo que se diga otra cosa, `a`, `b` e `y` tienen el mismo
ancho: el compilador extiende y recorta según las reglas de cada celda de yosys (`A_SIGNED`, `B_SIGNED`, anchos), así
que el núcleo no conoce esas reglas.

| op | Nombre | Efecto |
|---|---|---|
| 0x01 | COPY | `y[p0 .. p0+p2) ← a[p1 .. p1+p2)`: un campo de bits (concatenar, recortar) |
| 0x02 | EXT | `y ← a` extendido al ancho de `y` (bandera 0: con signo) o recortado |
| 0x10–0x14 | NOT, AND, OR, XOR, XNOR | bit a bit |
| 0x20–0x23 | ADD, SUB, NEG, MUL | módulo 2^ancho |
| 0x24–0x29 | DIVU, DIVS, MODU, MODS, DIVFLOOR, MODFLOOR | división truncada o al piso; entre 0, 0 |
| 0x30–0x35 | EQ, NE, LTU, LTS, LEU, LES | `y` de 1 bit |
| 0x40–0x42 | REDAND, REDOR, REDXOR | `y` de 1 bit |
| 0x50–0x53 | SHL, SHRU, SHRS, SHIFT | desplazamiento por `b` sin signo; SHIFT: `b` con signo (bandera 0), negativo a la izquierda, y relleno con el signo de `a` con la bandera 1 |
| 0x54 | SEL | `y ← a[b·p0 +: ancho(y)]`, 0 fuera de `a`; `b` con signo con la bandera 0 (`$shiftx`, `$bmux`) |
| 0x60 | MUX | `y ← c[0] ? b : a` |
| 0x70 | MEMRD | `y ← memoria p0 [a − desplazamiento]`; fuera de rango, 0 |

Banderas de una instrucción: bit 0 = operando con signo (`a` de EXT, `b` de SHIFT y SEL); bit 1 = SHIFT rellena con el
signo de `a`. Un desplazamiento de más del ancho satura (todo 0 o todo signo); los montos se acotan a ±2^40.

Celdas de yosys que el compilador acepta (`BitstreamCompiler.CombinationalCells` y los registros):
- combinacionales: `$not $pos $neg $and $or $xor $xnor $add $sub $mul $div $mod $divfloor $modfloor $eq $ne $eqx $nex
  $lt $le $gt $ge $reduce_and $reduce_or $reduce_bool $reduce_xor $reduce_xnor $logic_not $logic_and $logic_or $shl
  $sshl $shr $sshr $shift $shiftx $bmux $mux`;
- registros: `$dff $adff $aldff $dlatch $adlatch`;
- tri-estado: `$tribuf` hacia bits de un puerto de salida o `inout` (formato 4); uno interno ya es lógica;
- memoria: `$mem_v2` con lecturas asíncronas y escrituras por flanco (el orden de los puertos es su prioridad);
- `$scopeinfo` se ignora.

Cualquier otra celda (`$pow`, `$dffsr`, `$sr`, …) se rechaza al compilar con su tipo, su nombre y su lugar en el
VHDL.

### Errores del núcleo
`kvfpga_describe` convierte cada error en una frase con qué, dónde y por qué (regla 25):
`SHORT, MAGIC, VERSION, CRC, LAYOUT` (el archivo), `VECTOR, OPERAND, WIDTH, OPCODE, BITFIELD, OVERLAP, MEMORY, NAME,
BLOCK_PORT, DRIVER`
(un elemento: su sección, índice y campo, con el valor esperado y el obtenido), `ALIGN, ARENA` (la memoria que dio
quien llama), `PORT, DIRECTION` (el uso de la API) y `OSCILLATION` (la ejecución). Todo lo que protege la memoria se
revisa al abrir: un `.kbit` que abre no puede hacer que el núcleo lea o escriba fuera de su arena.

### Vectores de conformidad
- `conformance/kvfpga/cells.txt`: cada celda combinacional con parámetros y valores al azar (semilla fija, anchos de 1
  a 70, divisores en 0), evaluada por `yosys eval`, la semántica exacta de yosys. Lo escribe
  `tools/oracle.sh cells`; `--check` lo regenera y compara. La prueba `FpgaCellTests` corre cada vector en el núcleo
  (una `x` de yosys vale 0 aquí, D-HW24).
- `firmware/test/test_kvfpga`: el núcleo solo, con imágenes hechas a mano (formato, errores, flancos, latches,
  memoria, arranque), en la PC (`pio test -e native`).

## Formato 4: puertos con enable (HW-E10, D-HW38/D-HW39)
- **Cuándo se usa:** `Bitstream.ToBytes` escribe el formato 4 solo si el diseño tiene un puerto con enable (una salida
  de tri-estado o un `inout`). Si no, sale el 1 o el 2 como siempre, byte a byte igual.
- **¿Y el 3?** No se usa: los núcleos desde HW-E6 lo rechazan como desconocido, y una prueba del núcleo lo fija así.
- **Encabezado:** el de 72 bytes del formato 2 (bloques y parámetros en 0 si no hay); la palabra del offset 60, que en
  los formatos 1 y 2 es 0, es el número de **conductores (D)**.
- **Direcciones nuevas de un puerto:**
  - **5, `KVFPGA_DIR_TRISTATE`:** una salida con enable; su vector es el dato, y el anfitrión lo lee.
  - **6, `KVFPGA_DIR_INOUT`:** su vector es el valor de afuera; el anfitrión lo escribe (`kvfpga_set_input`) y lee
    el dato y el enable.
  - Un formato 1 o 2 con dirección 5 o 6 se rechaza (`OPERAND` en el campo dirección, con las que caben).
- **Sección Conductores** (D × 16 B, después de Parámetros): `puerto, dato (vector), enable (vector), 0`.
  - Hay una entrada por cada puerto 5 o 6, en el orden de los puertos.
  - El dato y el enable tienen el ancho del puerto; en un puerto 5, el dato es el vector del puerto.
- **El pad de un `inout`** se compila con instrucciones que ya existen (`NOT`, `AND`, `OR`): el diseño lee
  `pad = (enable & dato) | (~enable & afuera)`, bit a bit. El núcleo no tiene un opcode nuevo.
- **El núcleo revisa al abrir:** el error `DRIVER` para un puerto 5 o 6 sin su entrada, una entrada de otro puerto o
  repetida, y un dato distinto del vector en un puerto 5; `OPERAND` y `WIDTH` con la sección `DRIVER`.
  `kvfpga_describe` explica cada caso.
- **API (aditiva):** `kvfpga_driver(f, puerto, kvfpga_driver_info*)` da el dato y el enable; `kvfpga_set_input`
  acepta un puerto `INOUT`. En la PC: `NativeFpga.TriStates`, `DriverOf(puerto)` y `Text(puerto)` (con `Z` donde
  el enable vale 0); `FpgaPorts.Input` acepta un `inout`; `fpga sim` y el VCD muestran `z`, y el VCD agrega
  `<nombre>_outside` por cada `inout`.
- **Grabación:** el valor de afuera de un `inout` se graba como una entrada, y el CRC de las salidas cubre el dato y el
  enable (`docs/GRABACION.md`). El `.krec` no cambia de formato.

## Comparación con GHDL (D-HW25)
- **Estímulos y esperado:** GHDL corre el **testbench del autor, tal cual** (las mismas fuentes, opciones y tiempo
  de parada que la corrida de referencia de la bench) con `--trace-signals`, que imprime cada señal al elaborar y
  después de cada ciclo delta (`Now is 5ns +1`). El VCD no sirve para esto: su `#0` guarda el valor *después* de los
  deltas del instante 0 (un reloj declarado `'0'` que sube en el instante 0 parece uno declarado `'1'`) y junta los
  deltas de un instante (un dato que cambia un delta después del flanco parece cambiar en el mismo delta).
- **El DUT:** la instancia del testbench cuyos puertos son los de la red, elemento por elemento
  (`.tb(arq).uut@entidad(arq).d(3)`): la menos profunda. Si hay dos a esa profundidad, o el ancho de un puerto no
  coincide (genéricos del testbench), el caso queda fuera con esa causa.
- **Traza (`FpgaTrace`):** los puertos al elaborar (líneas `i`) y, por cada ciclo delta en que cambia alguno, sus
  valores nuevos (`t <fs> [+<delta>]`).
- **Encendido:** la FPGA enciende con las entradas de la elaboración (`kvfpga_power_up`, sin flancos), así que un
  cambio en el instante 0 desde un valor conocido es un flanco, como en GHDL.
- **Bits que salen de `U` o `X`:** en cualquier instante, un bit que deja un valor que no es 0/1 nunca es un flanco,
  porque `rising_edge` pide un valor conocido antes (`U → 1` no sube). Esos bits toman su valor nuevo primero, sin
  flancos (`kvfpga_power_up`), y el resto de las entradas del delta después, con flancos.
- **Deltas:** las entradas de cada ciclo delta se aplican en orden, y el núcleo se asienta tras cada uno. Un dato que
  cambia en el mismo delta que el flanco (`wait for` alineado con el reloj) entra con el flanco; uno que cambia un
  delta después (`wait until rising_edge(clk); d <= …`) llega después del flanco, como en GHDL.
- **Intervalos:** las salidas se comparan con el valor de GHDL **al final del intervalo**, justo antes del siguiente
  instante con cambios de entradas (o al final de la simulación). Así no cuentan los valores de paso dentro de un
  instante ni un `after` más corto que el intervalo, que la síntesis ignora.
- **Valores que no son 0/1** en la referencia (`U` antes del reset, `X`): no se comparan, se cuentan e informan. Una
  entrada que no es 0/1 vale 0 en el núcleo (un pin real lee 0 o 1).
- **Puertos con enable (HW-E10):** la traza declara un `inout` con su propia línea (`inout <nombre> <ancho>`), y se
  compara bit a bit:
  - `Z`, `H`, `L` o `W` esperado: el bit debe estar suelto (enable 0);
  - 0/1 esperado en una salida de tri-estado: enable 1 y el mismo dato;
  - 0/1 esperado en un `inout`: el pad (`enable ? dato : el último valor de afuera dado`) debe valer eso;
  - el valor de un `inout` en la traza también entra como su valor de afuera (`H`/`L` como 1/0).
  `TraceReport.Released` cuenta los valores comparados que tenían un bit suelto. Un puerto de la traza cuya dirección
  no cabe en la del diseño se rechaza con su causa.
- **Diferencias:** cada una da puerto, instante, valor esperado y obtenido, y pistas de las causas típicas entre
  simulación y síntesis (lista de sensibilidad incompleta, valor inicial que la síntesis no conserva, `after`,
  latch). Un error del núcleo se arregla (regla 33); en `conformance/kvfpga/known-diffs.tsv` solo entra una
  divergencia real entre simulación y síntesis, con su causa.

### Datos versionados (D-HW26)
`tools/oracle.sh regen --cases ../SimulatorBench/Cases` escribe en `conformance/kvfpga/bench/`:
- `index.tsv`: una fila por caso de la bench (`case, top, status, detail`) y, arriba, las versiones de GHDL y yosys y
  el script. `status` es `ok` o la causa de que no haya datos: `skip` (el caso no tiene variante VHDL o se salta),
  `n/a:ghdl` (GHDL no lo sintetiza), `n/a:yosys`, `n/a:netlist` (la red trae algo fuera de esta versión, D-HW24),
  `n/a:compile`, `n/a:reference` (el testbench no corre en GHDL) y `n/a:ports` (el DUT no se encuentra en la
  jerarquía con los puertos de la red).
- `<caso>.json.gz`: la red de yosys, tal cual.
- `<caso>.trace.gz`: los puertos del DUT al elaborar y en cada ciclo delta en que cambian (`FpgaTrace`).

`regen --check` regenera en memoria y lista, caso por caso, lo que cambió (estado, línea de la red o de la traza);
el job `kvfpga-oracle` del CI lo corre. La prueba `FpgaBenchTests` usa estos datos sin GHDL ni yosys.

**Casos propios** (`OwnCases`): diseños escritos para la vertiente, cada uno con su testbench en `tb/`, en
`conformance/kvfpga/blocks/` (los bloques de la placa con sus modelos, `docs/BLOQUES.md`) y
`conformance/kvfpga/tristate/` (HW-E10: `tri_buffer`, `bidir_bus`, `open_drain`, `const_z`, `internal_bus` y
`two_drivers_out`). `tools/oracle.sh blocks` y `tools/oracle.sh tristate` escriben su red y su traza; con `--check`
comparan, y el job `kvfpga-oracle` corre los dos. `FpgaBlockCosimTests` y `FpgaTriStateTests` reproducen cada traza en
el núcleo: todo coincide con GHDL, `Z` incluida.

## Genéricos
GHDL sintetiza con los valores por omisión de la entidad. Un testbench que asigna genéricos al DUT (`generic map`)
necesita esos valores en `ghdl synth -gNOMBRE=VALOR`. `GhdlReferenceSimulator.SynthAsync` (TestKit) aún no acepta
opciones, así que hoy la red de esos casos lleva los valores por omisión; la traza lo dice en su comentario y, si el
caso difiere por eso, `known-diffs.tsv` lo explica. El pedido va a la cola del motor (`--latches` también, abajo).

## Tipos de puerto
Se comparan los puertos que la síntesis codifica con un bit por elemento, de izquierda a derecha como los imprime
GHDL: `std_logic(_vector)`, `bit(_vector)`, `signed`, `unsigned` y `boolean`. En la bench, todos los casos
sintetizables usan solo `std_logic` (314 puertos) y `std_logic_vector` (204). Un puerto con otro número de elementos
en GHDL que de bits en la red, o con elementos de otro tipo (un entero), deja el caso en `n/a:ports`, con su causa.

## Censo de la bench (E4.1, 2026-12-20)
`tools/oracle.sh census` sobre los 149 casos de SimulatorBench, con GHDL 6.0.0 y Yosys 0.33:
- **136 sintetizan** con el script de arriba. 12 no pasan `ghdl synth` (`n/a:ghdl`): 4 con latches (GHDL pide
  `--latches`: `015-encoder-16to4`, `081-latch-d`, `082-latch-sr`, `112-ser-fsm`) y 8 que no son sintetizables a
  propósito (`wait` en procesos, `'last_value`, `'stable(t)`, subprogramas con `wait`). 1 no pasa yosys
  (`049-grey`: el Verilog de GHDL redeclara un `wire`).
- **Celdas** (casos que la usan, celdas en total): `$mux` 75/353, `$dff` 49/73, `$or` 48/109, `$eq` 45/389, `$not`
  42/80, `$and` 34/204, `$logic_not` 33/33, `$add` 24/59, `$adff` 19/26, `$reduce_or` 18/28, `$xor` 15/52,
  `$reduce_bool` 6/8, `$reduce_and` 6/8, `$ne` 6/8, `$mem_v2` 6/6, `$lt` 3/3, `$aldff` 2/2, `$sub` 1/2, `$gt` 1/1,
  `$shiftx` 1/1, `$mul` 1/1. Todas están en el conjunto de arriba; el resto del conjunto cubre lo que yosys produce
  para el VHDL de los alumnos y de las prácticas.
- 19 testbenches asignan genéricos; 3 diseños tienen avisos de `check` (bits sin fuente, que `setundef` pone en 0).

## HW6: la red del sintetizador de Kmila (E4.7, 2026-12-20)
La FPGA virtual ejecutará la red que da el sintetizador de Kmila (`KmilaSynthSource`, D-HW28) cuando esa red diga
todo lo que hace falta para ejecutarla igual que GHDL. Adivinar lo que no dice (el signo de una comparación, la
codificación de un estado, dónde cae un bit de un rango declarado `downto`) escondería errores (regla 33), así que el
traductor no se escribe todavía. `kvfpga-oracle hw6 --cases DIR [--parallel N]` lee la red pública del motor
(`DesignHierarchy.NetlistOf`, solo lectura) por cada caso de la bench y cuenta, por tipo, lo que le falta, con la
primera celda o valor de cada tipo para encontrarlo. No necesita GHDL ni yosys. Todo tipo de celda que el informe no
conoce cuenta como falta propia, así que «nada falta» nunca esconde una celda sin revisar; es una cota superior:
falta además comprobar que esos casos sean iguales al oráculo.

Resultado con el motor de `main` al 2026-12-20 (`docs/mediciones/2026-12-20-hw6-kmila.tsv`): Kmila sintetiza los
149 casos y **41 no dejan nada sin decir**. Lo que falta (casos, lugares):

| Falta | Casos | Lugares |
|---|---|---|
| rebanada en índices VHDL (la posición del bit depende del rango declarado) | 48 | 548 |
| valor inicial del registro (`Init="true"` sin el valor) | 25 | 44 |
| signo de una operación, comparación o extensión | 20 | 32 |
| control asíncrono plegado en D (`AsyncControls`) | 17 | 26 |
| literal de enumeración sin su codificación (nombres de estado) | 17 | 73 |
| asignación parcial (cómo se combina la parte) | 15 | 112 |
| operandos de anchos distintos (extensión no dicha) | 10 | 19 |
| índice en ejecución o memoria (orden de elementos y tiempo) | 8 | 11 |
| instancia sin aplanar (no hay red aplanada pública) | 7 | 12 |
| diagnósticos del sintetizador | 7 | 7 |
| proceso como caja negra | 3 | 3 |
| pin sobre una red que la red no declara (`144`–`146`, procedimientos con `wait`) | 3 | 3 |
| atributo de señal o flanco fuera de un `if` con reloj | 2 | 2 |

El pedido va a la cola del motor (`PENDIENTES_MOTOR_desde_la_UI.md`, «Origen: vertiente hardware»).
