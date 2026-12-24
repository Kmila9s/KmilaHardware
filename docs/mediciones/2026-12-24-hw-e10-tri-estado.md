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

## Placa (HIL) y firmware 0.8.0
- **RAM estática** (`esp32dev_debug`): 0.7.1 usa 85 872 B y 0.8.0 usa 86 512 B, +640 B. De ellos:
  - 512 B son el enable de `PortWords`;
  - 64 B son `driving_`;
  - 64 B son `out_slot_`.

  La flash: 1 381 267 B en 0.7.1 y 1 382 891 B en 0.8.0.
- **Suite HIL en el homelab, 0.8.0** (`hil-e10b`, 5 corridas tras el `/simplify`): 50 pasan y 3 se saltan (BLE y la segunda placa, como siempre) en 3 de las 5.
  - En las otras 2 falla `Record1` con `pwm_probe` («rises … PC 0, board 0»).
  - `TriState1` pasa en las 5.
  - «restarts nobody asked for» sigue en 8.
- **`Record1` sola, 0.8.0** (`ab-pwm-v080`): 10 de 10.
- **La misma suite con 0.7.1 de `main`** (`hil-e10c071`, mismos binarios del host): `Record1` con `pwm_probe` falla en 1 de 5 corridas, con el mismo mensaje (PC 0, placa 0). `TriState1` falla en las 5, como debe, porque pide 0.8.0.
- **Conclusión:** esa falla de `Record1` ya existía en 0.7.1 (HW-E7) y HW-E10 no la trae. La grabación y la reproducción coinciden (PC = placa); lo que falta es que la placa vea alguna subida del pad del PWM durante la corrida.
- **Pendiente aparte:** buscar la causa. La falla sale solo dentro de la suite completa.
