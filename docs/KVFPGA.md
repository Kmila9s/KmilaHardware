# FPGA virtual `kvfpga` y «bitstream Kmila» (`.kbit`), versión 1 (HW-E4, 2026-12-20)

El núcleo `kvfpga` ejecuta un diseño **sintetizado**: lo que haría una FPGA con él, no lo que hace el simulador RTL.
Es uno solo, en C++17, y corre en tres lugares (D-HW8):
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
read_verilog design.v
hierarchy -check -top <entidad>
proc; flatten; opt
memory -nomap -nordff        # memorias como $mem_v2; lecturas asíncronas, sus registros quedan como $dff
opt -full; wreduce
pmuxtree                     # $pmux → árboles de $mux
dffunmap                     # enable y reset síncrono de los FF → $dff + lógica
setundef -undriven -zero     # toda x o z constante, y todo bit sin fuente, vale 0 (D-HW24)
opt_clean -purge; check
write_json design.json
```
El script vive en `host/Kmila.Hardware.Oracle/YosysRunner.cs` (`Script`). Cambiarlo cambia los datos del oráculo: el
job `kvfpga-oracle` falla hasta que se regeneran y se revisa la diferencia.

## Semántica de FPGA (D-HW24)
- **Valor inicial:** cada registro arranca en su `init` (el valor inicial del VHDL, si la síntesis lo conservó), o
  en 0. Las memorias arrancan en su `INIT` o en 0.
- **Sin indefinidos:** una `x` en ejecución vale 0: división o módulo entre 0, desplazamiento fuera de rango en
  `$shiftx`, lectura de memoria fuera de rango.
- **Fuera de esta versión, con su causa:** tri-estado (`$tribuf`, `z` en un puerto), puertos `inout`, puertos de
  escritura «anchos» de memoria (`WR_WIDE_CONTINUATION`), lecturas de memoria síncronas (no aparecen con
  `-nordff`). El compilador da el tipo de celda o el parámetro, el nombre del net y la entidad.

## Modelo de ejecución
El estado son palabras de 32 bits. Cada **vector** (un puerto, la salida de una celda, un temporal) ocupa
`ceil(ancho/32)` palabras alineadas, con el bit 0 en el bit 0 de su primera palabra; los bits por encima del ancho
valen siempre 0.

Un **asentamiento** (`settle`), después de cambiar entradas:
1. Evalúa el programa combinacional completo, en el orden por niveles que fijó el compilador.
2. Aplica lo que actúa por nivel: reset asíncrono de los FF y latches transparentes. Si algo cambió, vuelve a 1.
3. Busca flancos: para cada FF y puerto de escritura de memoria, compara su bit de reloj con el del asentamiento
   anterior, según su polaridad.
4. Si hubo flancos: **todos** capturan su D (o dirección, dato y enable) con los valores de ahora, y después se
   confirman juntos, como en una FPGA (muestreo no bloqueante). Vuelve a 1, porque un FF puede ser el reloj de otro.
5. Si no hubo flancos ni cambios, guarda los relojes y termina.

Más de 64 vueltas en un asentamiento es una oscilación (un lazo combinacional a través de un latch, un reloj
derivado que no se estabiliza): error con las señales involucradas.

Los lazos combinacionales sin registro ni latch se rechazan **al compilar**, nombrando las señales del lazo.

## Formato `.kbit` v1
Todo en little-endian; cada sección empieza alineada a 4 bytes.

### Encabezado (64 bytes)
| Offset | Tamaño | Campo |
|---|---|---|
| 0 | 4 | `KBIT` |
| 4 | 2 | versión del formato (1) |
| 6 | 2 | banderas: bit 0 = hay nombres de watches |
| 8 | 4 | largo total del archivo, en bytes |
| 12 | 4 | CRC32 (IEEE 802.3, como zlib) de los bytes `[16, largo)` |
| 16 | 4 | palabras de estado (W) |
| 20 | 4 | vectores (V) |
| 24 | 4 | instrucciones (I) |
| 28 | 4 | flip-flops (F) |
| 32 | 4 | latches (L) |
| 36 | 4 | memorias (M) |
| 40 | 4 | puertos de escritura de memoria (WP) |
| 44 | 4 | palabras de memoria (MW) |
| 48 | 4 | puertos del diseño (P) |
| 52 | 4 | watches (K) |
| 56 | 4 | bytes de nombres (NB) |
| 60 | 4 | pines de placa (PN) |

### Secciones, en este orden
| Sección | Entradas | Contenido |
|---|---|---|
| Vectores | V × 8 B | `palabra:u32, ancho:u32` |
| Imagen inicial | W × 4 B | el estado al arrancar (constantes, `init` de registros) |
| Instrucciones | I × 32 B | `op:u8, banderas:u8, 0:u16, y, a, b, c, p0, p1, p2 : u32` |
| Flip-flops | F × 32 B | `reloj:u32 (vector), bit_reloj:u32, d, q, banderas, arst (vector), bit_arst, valor_arst (vector)` |
| Latches | L × 16 B | `en (vector), bit_en, d, q` y la polaridad en el bit 31 de `bit_en` |
| Memorias | M × 16 B | `ancho:u32, filas:u32, desplazamiento:u32, palabra_inicial:u32` (en el área de memoria) |
| Escrituras | WP × 32 B | `memoria, reloj, bit_reloj, banderas, en, dirección, dato, 0` |
| Imagen de memoria | MW × 4 B | contenido inicial de todas las memorias |
| Puertos | P × 16 B | `vector, dirección (0 entrada, 1 salida), nombre_off, nombre_len` |
| Watches | K × 12 B | `vector, nombre_off, nombre_len` (solo con la bandera 0) |
| Nombres | NB B | UTF-8, sin terminador |
| Pines | PN × 16 B | `puerto, bit, gpio, banderas` (bit 0 activo en bajo); solo en un `.kbit` para una placa |

Banderas de un FF: bit 0 = flanco de subida; bit 1 = tiene reset asíncrono; bit 2 = reset activo en alto.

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
| 0x50–0x53 | SHL, SHRU, SHRS, SHIFT | desplazamiento por `b` sin signo; SHIFT: `b` con signo (bandera 0), negativo a la izquierda |
| 0x60 | MUX | `y ← c[0] ? b : a` |
| 0x70 | MEMRD | `y ← memoria p0 [a − desplazamiento]`; fuera de rango, 0 |

El conjunto final de celdas de yosys que se aceptan se fija con el censo de la bench (E4.1, abajo).

## Comparación con GHDL (D-HW25)
- **Estímulos y esperado:** el VCD que GHDL escribe al correr el **testbench del autor, tal cual**. Los puertos del
  DUT se toman del nivel más bajo de la jerarquía donde estén todos los de `case.json`; si hay dos instancias con esos
  puertos, el caso queda fuera con esa causa.
- **Instantes:** cada vez que cambia alguna entrada, el núcleo aplica todos los cambios de ese instante y se asienta.
  Sus salidas se comparan con el valor de GHDL **al final del intervalo**, justo antes del siguiente cambio de
  entradas (o al final de la simulación). Así no dependen de los ciclos delta ni de los `after`, que la síntesis
  ignora.
- **Valores que no son 0/1** en la referencia (`U` antes del reset, `X`): no se comparan, se cuentan e informan. Una
  entrada que no es 0/1 vale 0 en el núcleo (un pin real lee 0 o 1).
- **Diferencias:** cada una da puerto, instante, valor esperado y obtenido, y pistas de las causas típicas entre
  simulación y síntesis (lista de sensibilidad incompleta, valor inicial que la síntesis no conserva, `after`,
  latch). Un error del núcleo se arregla (regla 33); en `conformance/kvfpga/known-diffs.tsv` solo entra una
  divergencia real entre simulación y síntesis, con su causa.

## Genéricos
GHDL sintetiza con los valores por omisión de la entidad. Un testbench que asigna genéricos al DUT (`generic map`)
necesita esos valores en `ghdl synth`; hasta tenerlos, el caso queda fuera con esa causa (el censo los cuenta).

## Censo de la bench (E4.1)
Pendiente: tipos de celda y de puerto que usa la bench, con el script de arriba.
