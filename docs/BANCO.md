# El banco del homelab

Una ESP32 DevKit (CP2102) conectada por USB al homelab (Raspberry Pi 5, 10.0.0.3, `/dev/ttyUSB0`). Las pruebas con la
placa real corren **sin nadie junto a ella**: las entradas se mueven por las líneas de control del puente USB y las
salidas se observan por el puente o leyendo los pads desde el firmware debug.

## Árbol de trabajo
- El árbol se copia con `rsync` a `~/kmila-hw/tree/`, sin `bin/`, `obj/`, `.pio/` ni `.git/`. Lleva `KmilaHardware`
  y los repos hermanos que el host referencia: `App/Kmila`, `Interpreter`, `Parser`, `LibraryCompiler`, `Debugger` y
  `TimeMachine`.
- PlatformIO vive en `~/kmila-hw/venv` y .NET en `~/.dotnet`.
- El homelab no tiene el workload de Android: compila siempre con `-p:TargetFrameworks=net10.0`, como el CI.

```bash
rsync -a --delete --exclude bin/ --exclude obj/ --exclude .pio/ --exclude .git/ KmilaHardware/ homelab:kmila-hw/tree/KmilaHardware/
```

## Flashear
```bash
cd ~/kmila-hw/tree/KmilaHardware/firmware
~/kmila-hw/venv/bin/pio test -e native                                         # lógica pura, en la Pi
~/kmila-hw/venv/bin/pio run -e esp32dev_debug -t upload --upload-port /dev/ttyUSB0
```
- `upload_speed = 115200`: el CP2102 de esta placa falla el cargador a 460800.
- Las pruebas de hardware necesitan la variante **debug**: `DISPLAY_TRACE` solo existe ahí.

## Correr las pruebas de la placa real
```bash
cd ~/kmila-hw/tree/KmilaHardware/host
export PATH=$HOME/.dotnet:$PATH
dotnet build -c Release -p:TargetFrameworks=net10.0
KMILA_HW_PORT=/dev/ttyUSB0 dotnet test Kmila.Hardware.Tests -c Release -p:TargetFrameworks=net10.0 --no-build --filter Category=Hardware
```
- Todas las clases de prueba de la placa real van en la colección `ESP32 board`, sin paralelismo: el puerto serie es
  uno solo. Si dos procesos lo abren a la vez, el segundo recibe «access denied».
- `kmila-board hello --port /dev/ttyUSB0` dice el firmware, la variante y la ida y vuelta: es la primera comprobación
  después de flashear. Justo después del flasheo la placa tarda unos segundos en arrancar.

## Sin manos en la placa: DTR y RTS
El circuito de auto-reset de la DevKit, el mismo que usa esptool, conecta:

| Línea del puente USB | Efecto |
|---|---|
| DTR activo, RTS suelto | GPIO0 (BOOT) a GND **sin** reiniciar: un botón presionado |
| DTR suelto | GPIO0 vuelve a alto (pull-up): botón suelto |
| RTS activo | EN a GND: reinicia el chip (no se usa en las pruebas; sirve para simular una desconexión) |

- BOOT puede ser una entrada del diseño (el reset del contador) o la fuente del reloj de la placa (`pin:GPIO0:falling:up`):
  así se prueba ir ciclo a ciclo.
- Los flancos por DTR son limpios: basta un antirrebote de 1–2 ms.
- Un display sin display: el mapa con `"trace": true` hace que la variante debug lea sus pads en cada barrido y los
  mande en `DISPLAY_TRACE` (cada 200 ms).

## Lo que se mide aquí
`tools/bench-all.sh` (HW0) espera a que la Pi esté en reposo (`MAX_LOAD`, `IDLE_WAIT`) y anota la carga de cada diseño.
Los resultados están en `docs/MEDICIONES.md`. La Pi también corre runners de CI y contenedores: una medición con carga
alta se marca así y no se da como capacidad.
