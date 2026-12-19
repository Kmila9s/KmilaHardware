# Seguridad del enlace por Wi-Fi

Decisión D-HW17: clave por PC y firma por trama, sin cifrado. El detalle de las tramas (desafío, etiquetas, firma de
8 bytes) está en [`PROTOCOLO.md`](PROTOCOLO.md#seguridad-rev-2); aquí se explica qué protege, qué no y cómo se opera.

## Qué se protege
| Ataque desde la red | Qué pasa |
|---|---|
| Abrir una sesión sin estar emparejado | La placa pide `AUTH` antes de cualquier orden (`AUTH_REQUIRED`). Una clave que no tiene recibe `AUTH_FAILED` y la conexión se cierra; después de 3 fallos seguidos espera 1 s por intento. |
| Inyectar o alterar una trama en una sesión abierta | Cada trama lleva una firma HMAC-SHA256 truncada a 8 bytes con la clave de la sesión. Una firma mala termina la sesión. |
| Repetir tramas grabadas | La firma incluye un contador por sentido que no viaja; una trama repetida ya no coincide. La clave de la sesión cambia en cada conexión (nonces nuevos de las dos partes). |
| Hacerse pasar por la placa | `AUTH_OK` lleva la etiqueta de la placa; la PC la comprueba antes de mandar nada más. |
| Cambiar el Wi-Fi o emparejar otra PC | `WIFI_*`, `PAIR`, `UNPAIR` y `SET_BAUD` solo se aceptan por USB (`USB_ONLY` por TCP). |
| Quitar la placa a quien la usa | Una sesión a la vez: otra conexión recibe `BUSY`. La sesión termina sola tras un silencio (3 s por USB, 15 s por Wi-Fi), así que una PC caída no la retiene. |

Las pruebas `Esp32LinkHardwareTests` comprueban con la placa real la clave desconocida, las órdenes sin `AUTH` y la
segunda PC ocupada. La trama alterada y la repetida se prueban con la placa en memoria por TCP real (`WifiTests`).

## Qué no se protege (y por qué)
- **El tráfico no va cifrado.** Por la red viajan niveles de pines, contadores y el nombre de la placa; nunca
  contraseñas ni claves. Cifrar costaría tiempo de la placa en cada trama y no protege nada que importe aquí.
- **Quien tiene la placa en la mano puede leer su NVS**, donde están la contraseña del Wi-Fi y las claves de las PCs.
  Antes de prestar o tirar una placa: `kmila-board wifi forget --port …` y `kmila-board wifi unpair --port … --all`.
- **mDNS anuncia la placa** (nombre, firmware, variante, si está ocupada) a toda la red local. Es lo que permite
  encontrarla; no da acceso.

## Dónde viven los secretos
| Secreto | Dónde está | Dónde nunca está |
|---|---|---|
| Contraseña del Wi-Fi del lugar | La escribe el usuario en un aviso oculto (`wifi setup`); queda en la NVS de la placa | Archivos, argumentos, la pantalla, el tráfico por Wi-Fi, `wifi status` |
| Contraseña de la red propia | Igual (`wifi ap`) | Igual |
| Clave de emparejamiento (32 bytes por PC) | La NVS de la placa y el almacén de secretos de la PC (`docs/PLATAFORMAS.md`) | Archivos, argumentos, la pantalla, el tráfico por Wi-Fi |
| Clave de la sesión | Memoria de las dos partes mientras dura la conexión | Ningún lugar persistente |

- Para scripts: `--password-stdin` y `--key-stdin`. No hay opción para pasar una contraseña o una clave como argumento,
  porque los argumentos se ven en la lista de procesos y en el historial del shell.
- `wifi status` lista los nombres de las PCs emparejadas, nunca sus claves.
- La placa guarda hasta 4 PCs. El mismo nombre reemplaza su clave; con 4, `PAIRING_FULL` pide quitar una.
- Las pruebas del banco emparejan una clave efímera (`hil-xxxxxxxx`) que solo vive en memoria y la quitan de la placa
  al terminar.

## Operación
- **Emparejar:** `kmila-board wifi pair --port … --name NOMBRE`. Por USB, porque el USB es la prueba de que la placa
  está en manos de quien empareja. Una PC sin la placa conectada se empareja a través de la que la tiene con `--via`
  (la clave viaja por la entrada estándar del comando remoto, normalmente SSH).
- **Una PC perdida o prestada:** `kmila-board wifi unpair --port … --name NOMBRE`. Su clave deja de servir de
  inmediato; las demás siguen.
- **Una placa que cambia de dueño:** `wifi forget` y `wifi unpair --all`.
- **Errores:** una clave que la placa no conoce dice que se empareje otra vez por USB y con qué comando; una firma
  mala dice qué trama de la sesión fue (número, tipo y tamaño) y que se alteró, se inyectó o se repitió en la red, y
  termina la sesión. Ningún error muestra una clave.

## Costo en la placa
El HMAC-SHA256 de una trama tarda ≈ 83 µs en la ESP32 (PSA de mbedTLS, medido en E3.2). A los ritmos que permite el
Wi-Fi (`docs/MEDICIONES.md`) firmar y comprobar no es el límite.
