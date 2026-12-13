# core/ — reservado

Núcleo C/C++ de la FPGA virtual (M-FPGA-placa y M-FPGA-Kmila): uno solo, compilado para el firmware, como librería
nativa de Kmila y como Wasm. Empieza en HW4 (`PLAN_2026-12-12_hardware_y_circuitos.md`). La red de GHDL/yosys solo
entra en CI como oráculo; el producto usará la red del sintetizador de Kmila (HW6, por la cola del motor).
