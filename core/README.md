# core: el núcleo `kvfpga`

La FPGA virtual de Kmila: ejecuta un «bitstream Kmila» (`.kbit`). La especificación está en `../docs/KVFPGA.md`.
Un solo código para la PC y la ESP32:
- **PC:** `cmake -S core -B core/build && cmake --build core/build` hace la librería compartida que carga
  `host/Kmila.Hardware/Fpga/NativeFpga.cs`. El proyecto `Kmila.Hardware` la compila solo, si encuentra CMake.
- **Firmware y pruebas nativas:** PlatformIO la toma como librería (`library.json`, `lib_extra_dirs` en
  `firmware/platformio.ini`); las pruebas están en `firmware/test/test_kvfpga`.

Sin memoria dinámica ni dependencias fuera de la biblioteca de C: quien llama da la memoria (`kvfpga_measure`).

La red de GHDL/yosys solo entra en desarrollo y en el CI, como oráculo (`host/Kmila.Hardware.Oracle`). El producto
usará la red del sintetizador de Kmila (HW6, por la cola del motor).
