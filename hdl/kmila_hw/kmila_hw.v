// kmila_hw: the board's blocks (docs/BLOQUES.md). Written by kmila-board fpga library: do not edit.
// Black boxes for yosys (read_verilog -lib): synthesis keeps each block as one cell. keep: a block with no outputs stays too.

(* blackbox, keep *) module kmila_pwm #(parameter FREQ_HZ = 1000, parameter RES_BITS = 8)
  (input clk, input [RES_BITS-1:0] duty, input enable);
endmodule

(* blackbox, keep *) module kmila_uart #(parameter BAUD = 115200)
  (input clk, input [7:0] tx_data, input tx_valid, output tx_ready, output [7:0] rx_data, output rx_valid, input rx_ready, output rx_overrun);
endmodule

(* blackbox, keep *) module kmila_udp #(parameter LOCAL_PORT = 4210, parameter REMOTE_PORT = 0)
  (input clk, input [7:0] tx_data, input tx_last, input tx_valid, output tx_ready, output [7:0] rx_data, output rx_last, output rx_valid, input rx_ready, output link_up);
endmodule

(* blackbox, keep *) module kmila_espnow
  (input clk, input [47:0] tx_dest, input [7:0] tx_data, input tx_last, input tx_valid, output tx_ready, output tx_done, output tx_ok, output [47:0] rx_src, output [7:0] rx_data, output rx_last, output rx_valid, input rx_ready);
endmodule

(* blackbox, keep *) module kmila_ble #(parameter NAME = "kmila")
  (input clk, output connected, output [7:0] rx_data, output rx_last, output rx_valid, input rx_ready, input [7:0] tx_data, input tx_last, input tx_valid, output tx_ready);
endmodule
