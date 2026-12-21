# Plataformas: qué sistema llega a la placa y por dónde

Decisiones D-HW16–D-HW22 (`PLAN_2026-12-14_hw_E3_wifi_y_multiplataforma.md`). La placa se usa por USB o por Wi-Fi, con
las mismas tramas y el mismo resultado por ciclo. El Wi-Fi es la vía común a todos los escritorios y la que servirá
en los móviles. El código de la PC no depende del sistema; lo que cambia es dónde se guarda la clave y qué permisos pide
el sistema.

## Tabla
| Sistema | USB | Wi-Fi (red del lugar) | Red propia de la placa | Clave de emparejamiento |
|---|---|---|---|---|
| **Linux** (Debian 13, Raspberry Pi 5, el homelab) | Probado: HIL completo, con la FPGA en la placa (HW-E5) | Probado: HIL completo, con la FPGA cargada por Wi-Fi firmado | Probado: `Category=HardwareAp` con NetworkManager | Secret Service (`secret-tool`); sin él, `--key-stdin` |
| **macOS** (27.2, Mac M1) | Sin probar con la placa (la placa vive en el homelab); el código es el mismo de Linux | Probado: `find`, `hello`, corridas de 4 Hz a 10 kHz; la FPGA de la placa (`fpga load/speed/erase` y la prueba 9 de HW-E5) | Sin probar | Llavero, probado |
| **Windows** | Sin probar (no hay equipo) | Sin probar | Sin probar | Credential Manager, sin probar |
| **Android, iOS/iPadOS** | Fuera de esta etapa (I-USB-móvil) | Por la integración con la App | Por la integración con la App | `SecureStorage` de MAUI, por la integración |

«Probado» quiere decir con la ESP32 real del banco (`docs/BANCO.md`), no solo con la placa en memoria.

## USB
- **Abrir el puerto no reinicia la placa** (desde el firmware 0.3.0 y el host de HW-E3). El circuito de auto-reset de
  la DevKit baja EN mientras RTS está activo y DTR no. Linux y macOS activan las dos líneas al abrir el puerto; si se
  soltara primero DTR, la placa pasaría por ese estado y se reiniciaría (perdería su Wi-Fi y la sesión que tuviera).
  `SerialLink.OpenPort` abre con las líneas como las dejó el sistema y suelta RTS antes que DTR. Probado en Linux;
  macOS usa el mismo controlador de puerto de .NET y la misma regla. En Windows el puerto abre con las dos líneas
  sueltas: no hay nada que deshacer (sin probar).
- Al abrir, la sesión anterior de ese USB se cierra en la placa (pines a entrada, reloj en el ciclo 0, displays
  apagados): una sesión nueva siempre empieza limpia aunque la placa no se haya reiniciado.
- **Velocidad negociada:** la sesión arranca a 115 200 y sube a 921 600 con `SET_BAUD`. Si el `PING` de prueba falla,
  las dos partes vuelven a 115 200 y el resumen lo dice. `--baud` fija una velocidad.
- **Controladores del puente USB (CP210x, CH340):**
  - Linux: vienen en el kernel (`cp210x`, `ch341`). El usuario necesita el grupo `dialout` para abrir `/dev/ttyUSB*`.
  - macOS: la placa aparece como `/dev/cu.usbserial-*` o `/dev/cu.SLAB_USBtoUART`. Si no aparece, falta el controlador
    del fabricante del puente (Silicon Labs o WCH).
  - Windows: aparece como `COMn`; si no, el controlador del fabricante (sin probar).
- **macOS lista también los puertos Bluetooth** (`/dev/cu.Bluetooth-Incoming-Port` y los de audífonos emparejados).
  `kmila-board find` los muestra porque son puertos serie del sistema; no son placas.

## Wi-Fi
- La ESP32 solo usa **2.4 GHz**. Si la red del lugar es solo de 5 GHz, `wifi setup` lo dice («no ve la red. La ESP32 solo
  usa 2.4 GHz: ¿la red es de 5 GHz o está lejos?») y la salida es la red propia.
- **Descubrimiento:** `kmila-board find` usa un lector mDNS propio (consulta con respuesta unicast, RFC 6762 §6.7), así
  que no hace falta `nss-mdns` (Linux), Bonjour (Windows) ni que el sistema resuelva `.local`. Si mDNS no pasa (redes
  que lo filtran), `--board tcp:IP` siempre funciona; la IP la da `kmila-board wifi status --port …` por USB.
- **Redes que aíslan a los equipos** (comunes en escuelas): la PC no llega a la placa aunque las dos estén conectadas.
  El error de conexión lo sugiere; la salida es la red propia (`kmila-board wifi ap`).
- **Ritmo de envío:** por Wi-Fi el puente junta las salidas cada 5 ms. Un paquete por estado saturaba la radio de la
  ESP32 y TCP se detenía en retransmisiones de ~400 ms. Por USB no hay espera.
- **Permisos y cortafuegos:**
  - macOS: desde la Terminal no pidió permiso de «Red local» (27.2). Una app empaquetada necesitará
    `NSLocalNetworkUsageDescription` y `NSBonjourServices` = `_kmila._tcp` en su Info.plist.
  - Windows: el cortafuegos pregunta la primera vez que `kmila-board` escucha la respuesta de mDNS. Sin permiso,
    `find` no ve placas pero `tcp:IP` sigue funcionando (sin probar).
  - Linux: un cortafuegos local que bloquee UDP entrante bloquea la respuesta de mDNS; la conexión TCP sale y no
    necesita reglas.

## Red propia de la placa
- `kmila-board wifi ap --port …` la crea: `Kmila-<id>`, WPA2, con la contraseña que el usuario escribe en un aviso
  oculto. La placa queda en 192.168.4.1. `wifi setup --port …` sin `--ssid` la regresa a la red que ya guardaba.
- Cualquier sistema se une a ella como a cualquier red. En Linux con NetworkManager, la prueba del banco lo hace con
  `nmcli` y la contraseña en un archivo temporal de modo 0600 que se borra al terminar (`docs/BANCO.md`).
- La PC que se une a la red propia pierde su red de siempre mientras tanto (salvo que tenga otra interfaz, como el
  homelab con `eth0`).

## Dónde vive la clave de emparejamiento
`SecretStores.ForThisSystem()` elige el almacén en un solo punto (`docs/SEGURIDAD.md`):

| Sistema | Almacén | Notas |
|---|---|---|
| macOS | Llavero (`security`), servicio `kmila-board`, cuenta = nombre de la placa | La clave entra por la entrada estándar de `security -i`, nunca como argumento |
| Linux | Secret Service (`secret-tool`) | Necesita `libsecret-tools` y un llavero activo (GNOME Keyring, KWallet). En un servidor sin sesión gráfica (el homelab) no hay: se usa `--key-stdin` |
| Windows | Credential Manager (`CredWriteW`/`CredReadW`) | Sin probar |
| Pruebas | En memoria | Claves efímeras que se borran de la placa al terminar |

Emparejar una PC que no tiene la placa conectada: `kmila-board wifi pair --via "ssh HOST /ruta/a/kmila-board" --port
/dev/ttyUSB0 --name NOMBRE`. La clave se genera y se guarda en el almacén local, y viaja por la entrada estándar del
comando remoto.

## Móviles (para la integración con la App)
- **iOS/iPadOS:** no hay USB serie genérico; solo Wi-Fi. Info.plist con `NSLocalNetworkUsageDescription` y
  `NSBonjourServices`. Emparejar sin USB necesita un intercambio de claves con confirmación física (fuera de HW-E3).
- **Android:** `System.IO.Ports` no sirve. Wi-Fi con `MulticastLock` para mDNS. El USB (API USB Host con controladores
  CDC-ACM, CP210x y CH34x) es la investigación I-USB-móvil (D-HW22), junto con Web Serial y WebUSB en el navegador.
