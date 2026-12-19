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

## Wi-Fi (HW-E3)
- **La red del banco:** el homelab está en la red Wi-Fi del lugar por `wlan0` y su SSH va por `eth0`, así que cambiar
  `wlan0` de red no corta la sesión. La Mac del banco está en la misma red. El nombre de la red no se escribe en los
  repos públicos.
- **La placa se une a la red una sola vez**, con la contraseña escrita por el usuario en un aviso oculto (D-HW19):
  `ssh -t homelab /home/miku/kmila-hw/bin/kmila-board wifi setup --port /dev/ttyUSB0 --ssid RED`. La ruta va completa:
  con `~` sin comillas, el shell de la Mac la expande a su propio `HOME`. `tools/install-cli.sh` deja la CLI en
  `/home/miku/kmila-hw/bin/kmila-board`.
- **Emparejar la Mac:** `kmila-board wifi pair --via "ssh -o ControlPath=none homelab /home/miku/kmila-hw/bin/kmila-board"
  --port /dev/ttyUSB0 --name mac-banco`. La clave queda en el llavero de la Mac (servicio `kmila-board`, cuenta = nombre
  de la placa). El homelab no tiene Secret Service: allí la clave se pasa con `--key-stdin`.

```bash
cd ~/kmila-hw/tree/KmilaHardware/host
KMILA_HW_PORT=/dev/ttyUSB0 KMILA_HW_WIFI=kmila-945b14 \
  dotnet test Kmila.Hardware.Tests -c Release -p:TargetFrameworks=net10.0 --no-build --filter Category=Hardware
```
- `KMILA_HW_WIFI` nombra la placa (como la dan `find` y `wifi status`) o `tcp:IP`. Con `KMILA_HW_PORT`, las pruebas
  emparejan por USB una clave efímera (`hil-xxxxxxxx`) y la quitan al final; las `hil-*` que quedaran de una corrida
  interrumpida se quitan al empezar. Sin `KMILA_HW_PORT` (la Mac), usan la clave del almacén de secretos y se omiten
  las que necesitan el USB.
- `Esp32LinkHardwareTests` cubre: dirección por USB = dirección por mDNS, el contador por Wi-Fi a 50 Hz, 2 kHz y
  10 kHz (cada ciclo aplicado, LEDs uno por uno), clave desconocida, órdenes sin `AUTH`, segunda PC ocupada, reinicio
  por RTS a media corrida, caída del Wi-Fi (`WIFI_DROP`, solo debug) y USB negociado a 921 600.
- Las pruebas de Wi-Fi comprueban que el resultado sea correcto, no el ritmo: el ritmo depende de la red y se mide
  aparte (`docs/MEDICIONES.md`).

### La red propia de la placa (`Category=HardwareAp`)
```bash
KMILA_HW_PORT=/dev/ttyUSB0 KMILA_HW_WIFI=kmila-945b14 KMILA_HW_AP_IFACE=wlan0 \
  dotnet test Kmila.Hardware.Tests -c Release -p:TargetFrameworks=net10.0 --no-build --filter Category=HardwareAp
```
- Solo Linux con NetworkManager, y solo si `KMILA_HW_AP_IFACE` nombra la interfaz que puede cambiar de red. Necesita
  `sudo -n nmcli` sin contraseña (el usuario del homelab lo tiene).
- La prueba pone la placa en red propia con una contraseña aleatoria, une `wlan0` con un perfil temporal
  (`kmila-hil-ap`, sin autoconexión ni ruta por omisión) y la contraseña en un archivo de modo 0600, corre 50 `PING` y
  el contador, y al final borra el archivo y el perfil, regresa `wlan0` a su perfil y la placa a su red guardada. Si
  algo del regreso falla, la prueba falla y dice qué quedó sin regresar.

### Lo que aprendimos del banco
- **Abrir el USB reiniciaba la placa** (y con ella el Wi-Fi, 8 s fuera de la red): Linux activa DTR y RTS al abrir.
  Desde HW-E3 el puerto abre sin pasar por el estado que reinicia (`docs/PLATAFORMAS.md`). RTS sigue sirviendo para
  reiniciarla a propósito.
- **Los registros del ESP-IDF salen por el mismo UART** y rompían tramas: el firmware los apaga
  (`esp_log_level_set("*", ESP_LOG_NONE)`); los mensajes propios van por `LOG`.
- **Un saludo que llega dañado mientras la placa arranca** (después de un reinicio) es ruido del arranque, no un
  rechazo: la PC lo avisa y saluda otra vez.

## Lo que se mide aquí
`tools/bench-all.sh` (HW0) espera a que la Pi esté en reposo (`MAX_LOAD`, `IDLE_WAIT`) y anota la carga de cada diseño.
Los resultados están en `docs/MEDICIONES.md`. La Pi también corre runners de CI y contenedores: una medición con carga
alta se marca así y no se da como capacidad.
