# Cableado seguro

Lo que una ESP32 DevKit puede mover sin dañarse, y cómo cablear lo que pide más. Valores de la hoja de datos de la
ESP32 (3,3 V): la tabla 5-3 da unos 40 mA **típicos** de fuente por pin (20 mA en los pines de VDD_SDIO: GPIO6–11, 16
y 17) y 28 mA de sumidero, que bajan cuantos más pines del mismo dominio dan corriente; no imprime un máximo absoluto
por pin. Cada número, con su tabla y su hoja, está en `boards/esp32-devkitc.json` (`electrical`, HW-E9).

## LEDs y botones (M-Puente, E1)
- **LED en una salida:** resistencia en serie de 330 Ω a 1 kΩ (unos 2–4 mA con un LED rojo). Nunca un LED directo
  al pin.
- **Botón en una entrada:** entre el pin y GND, con `"pull": "up"` y `"activeLow": true` en el mapa. No hace falta
  resistencia externa: la ESP32 tiene pull-up interno en los pines que la ficha marca con `pullUp`.
- Los pines `in` (GPIO34–39) solo leen y no tienen pull interno: con un botón necesitan una resistencia externa
  de 10 kΩ.

## Display de 7 segmentos multiplexado (HW-E2)
Un dígito con sus 7 segmentos encendidos pide unos 70 mA (7 × 10 mA) en su pin común: **ningún pin de la ESP32 lo
puede dar.** El común de cada dígito va por un transistor, y cada segmento lleva su propia resistencia.

```
            3,3 V
              │
           ┌──┴──┐ PNP (BC557, 2N3906)          un transistor por dígito
  GPIO27 ──┤ 1 kΩ├─ base   emisor a 3,3 V       (ánodo común: el dígito se selecciona en bajo)
           └──┬──┘ colector
              │
         ánodo común del dígito 0
              │  segmentos a…g del display
  GPIO18 ── 220 Ω ── a        una resistencia por segmento (no una en el común:
  GPIO19 ── 220 Ω ── b        el brillo cambiaría con el número de segmentos)
     …
  GPIO26 ── 220 Ω ── g
```

- **Ánodo común** (como el `Contador_9999` y `maps/contador_9999-esp32.json`):
  - PNP en el ánodo de cada dígito; el dígito se selecciona en bajo (`DigitsActiveLow`);
  - cada segmento se enciende en bajo (`SegmentsActiveLow`). Es lo que la placa elige por omisión para un diseño
    `"polarity": "anode"`.
- **Cátodo común:** NPN (BC547, 2N3904) en el cátodo, con el emisor a GND y 1 kΩ en la base. El dígito se selecciona
  en alto y los segmentos se encienden en alto. En el mapa: `"segmentsActiveLow": false, "digitsActiveLow": false`.
- **Corriente por segmento:** con 220 Ω y un LED rojo (≈ 1,8 V) son unos 6 mA de pico. Como cada dígito solo está
  encendido ¼ del tiempo con 4 dígitos, el brillo medio es el de ≈ 1,5 mA continuos: visible en interiores. Para más
  brillo, baja a 150 Ω, sin pasar de ~10 mA por pin.
- **Ciclo de trabajo:** el firmware enciende un dígito a la vez, nunca dos, y apaga el anterior antes de cambiar los
  segmentos, así que no hay «fantasmas». El tiempo mínimo por dígito es 100 µs (`refreshHz × dígitos ≤ 10 000`).
- **Pines del mapa de demostración:** segmentos en GPIO18, 19, 21, 22, 23, 25 y 26; dígitos en GPIO27, 32, 33 y 14.
  Ninguno es de arranque ni de la flash. GPIO2 queda como eco del reloj (el LED azul de la DevKit).

## Reloj de la placa
- **Eco del reloj (`echoPin`):** una salida que copia el reloj. Sirve para verlo en un LED, a 4 Hz, o en un
  osciloscopio.
- **Reloj por pin:**
  - con un oscilador externo (un 555, un generador), la señal debe ser de 3,3 V. Un oscilador de 5 V necesita un
    divisor o un convertidor de nivel;
  - con un botón: `"edge": "falling", "pull": "up", "debounceMs": 20`.

## Líneas compartidas: `inout` y drenaje abierto (HW-E10)
Un puerto con enable (una salida de tri-estado o un `inout`) suelta su pin cuando el diseño pone `Z`: el pin queda
como entrada con el pull del mapa. Solo corre en la FPGA de la placa (firmware 0.8.0); el puente aún no maneja `Z`.
- **Drenaje abierto (I²C, un bus de un hilo):** el diseño solo maneja `'0'` y suelta con `'Z'`
  (`sda <= '0' when bajar = '1' else 'Z'`). En el mapa, `"dir": "inout"` (o `"out"` si el diseño no lo lee) con
  `"pull": "up"`. El pull-up interno (unos 45 kΩ) basta para probar a pocos kHz; un bus real lleva su resistencia
  externa de 2,2–10 kΩ a 3,3 V, nunca a 5 V.
- **Bus bidireccional con otro dispositivo:** dos salidas que manejan a la vez niveles distintos se pelean
  (contención) y se dañan a la larga. Pon una resistencia en serie de 220–470 Ω en la línea: limita la corriente si
  los dos manejan a la vez, y el pin sigue leyendo bien. La contención no la ve la FPGA virtual; la modela circuitos.
- **Pines:** un `inout` pide un GPIO que sea entrada y salida; GPIO34–39 solo leen y se rechazan al compilar el mapa
  y al cargar. Evita los pines de arranque (GPIO0, 2, 5, 12 y 15) en una línea que otro dispositivo pueda tener abajo
  al encender.
