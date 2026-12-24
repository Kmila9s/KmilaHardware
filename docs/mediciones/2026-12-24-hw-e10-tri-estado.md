# HW-E10, E10.0: qué hacen GHDL y yosys con `Z` e `inout` (2026-12-24)

GHDL 6.0.0 (`ghdl synth --std=08 --out=verilog`) y Yosys 0.33 (contenedor `kmila-hw-oracle` del homelab) sobre los seis
diseños de `conformance/kvfpga/tristate/`. «Hoy» es el script de la red de referencia (`YosysScript.Default`, antes `YosysRunner.Script`);
«variante» es el mismo con `tribuf -merge -logic` después de `flatten` y sin `setundef -undriven -zero` (D-HW40).

## Lo que escribe GHDL
- Un tri-estado es un `assign n = en ? x : N'bz;` (la `z` en minúscula; en una concatenación, `{2'bZ, a}`).
- Un `inout` es un puerto `inout` con dos alias: `\n0.oport` (lo que maneja el diseño) y `\n0.o` (lo que lee).
- Dos conductores sobre una señal son dos `assign n = …; // resolver` al mismo net. GHDL los sintetiza (también en un
  puerto de salida), así que `internal_bus` y `two_drivers_out` entran como casos.

## Hoy: la `Z` desaparece sin aviso (regla 33)
| Diseño | Red de hoy |
|---|---|
| `tri_buffer` | `y = a`, `bus_out = d`, `p_out = not d`: las tres manejan siempre |
| `bidir_bus` | `data` = el registro, siempre manejado; el diseño nunca lee lo de afuera (`seen = q`) |
| `open_drain` | `sda` = `'0'` constante: la línea queda siempre abajo |
| `const_z` | los bits `Z` valen `0` |
| `internal_bus` | `a` y `b` quedan **en el mismo net** (yosys: «multiple conflicting drivers»); `y = a` |
| `two_drivers_out` | igual: `a` y `b` en un solo net, `y = a` |

Causa, en el código de yosys 0.33: `setundef` reemplaza toda constante que no es 0/1 (`bit.data > State::S1`), `z`
incluida y también en las conexiones del módulo (`assign y = 1'bz`); y `opt -full` (`mux_undef`) quita la rama
indefinida de un `$mux`. Ningún caso de la bench usa `Z`, así que nada lo había mostrado.

## Variante
| Diseño | Red |
|---|---|
| `tri_buffer` | tres `$tribuf` (A, EN, Y) sobre `y`, `bus_out` y `p_out` |
| `bidir_bus` | `$tribuf` (A = registro, EN = `oe`, Y = `data`); `seen` y el `$mux` de `we` leen `data` |
| `open_drain` | `$tribuf` (A = `0`, EN = `pull_low`, Y = `sda`); `level` y el contador leen `sda` |
| `const_z` | los bits del puerto son `"z"` en el JSON (`y = [a0, a1, z, z]`, `off = [z]`) |
| `internal_bus` | un `$mux` (`sel ? b : a`): el tri-estado interno se volvió lógica |
| `two_drivers_out` | un `$tribuf` con A = `$mux` de los dos datos y EN = `$reduce_or` de los dos enables |

Sin avisos de `check`. El único aviso es el de `read_verilog` («Yosys has only limited support for tri-state logic»),
que sale también con el script de hoy.

## Consecuencias para el plan
- La detección: el Verilog de GHDL tiene una constante binaria con `z` o `Z` (`N'b…z…`).
- `tribuf` deja un `$tribuf` solo en bits de puertos (`port_output`, que también vale para `inout`); un `inout` que
  el diseño lee es el mismo net que la `Y` del `$tribuf`.
- Una `z` constante solo queda en bits de puertos; una `z` en otro lugar (rama parcialmente `Z`) se compila como 0
  con aviso (D-HW38).
