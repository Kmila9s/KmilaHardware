# The virtual FPGA's oracle (HW-E4, D-HW6: GHDL and yosys only in CI and development, never in the product), in the
# same environment as the CI's .ghdl-6 and .yosys templates (kmila-9s/ci-templates): the .NET 10 SDK on Ubuntu noble,
# GHDL 6.0.0 with the llvm backend built from its release source (pinned by SHA-256: GHDL publishes no Linux aarch64
# binaries) and yosys from Ubuntu. Built and run by tools/oracle.sh.
FROM mcr.microsoft.com/dotnet/sdk:10.0-noble
ARG GHDL_VERSION=6.0.0
ARG GHDL_SRC_SHA256=2d84fbd0b238a26928e89a0256274072c6b40af1969a4f4c7be57ec3515bc622
# Runtime of the llvm backend (gcc links each elaborated design; LLVM, GNAT and zlib at run time) and yosys; the build
# tools are removed after the build.
RUN apt-get update -qq \
    && apt-get install -y -qq --no-install-recommends ca-certificates curl gcc libc6-dev zlib1g-dev libgnat-13 libllvm18 yosys > /dev/null \
    && apt-get install -y -qq --no-install-recommends gnat g++ make llvm-18-dev > /dev/null \
    && curl -fsSL --retry 3 -o /tmp/ghdl-src.tgz "https://codeload.github.com/ghdl/ghdl/tar.gz/refs/tags/v${GHDL_VERSION}" \
    && echo "${GHDL_SRC_SHA256}  /tmp/ghdl-src.tgz" | sha256sum -c - \
    && mkdir -p /tmp/ghdl-src && tar -xzf /tmp/ghdl-src.tgz -C /tmp/ghdl-src --strip-components=1 \
    && cd /tmp/ghdl-src && CXX=g++ ./configure --with-llvm-config=llvm-config-18 --prefix=/opt/ghdl > /dev/null \
    && make CXX=g++ -j"$(nproc)" > /dev/null && make install > /dev/null \
    && cd / && rm -rf /tmp/ghdl-src /tmp/ghdl-src.tgz \
    && apt-get purge -y -qq gnat g++ make llvm-18-dev > /dev/null && apt-get autoremove -y -qq > /dev/null \
    && rm -rf /var/lib/apt/lists/*
ENV PATH=/opt/ghdl/bin:$PATH
# Smoke tests, as the CI templates do: GHDL runs a design; yosys reads Verilog.
RUN mkdir -p /tmp/s && cd /tmp/s \
    && printf "entity t is end;\narchitecture a of t is signal s : bit := '1'; begin end;\n" > t.vhdl \
    && ghdl -a --std=08 t.vhdl && ghdl --elab-run --std=08 t --vcd=t.vcd --stop-time=1ns && test -s t.vcd \
    && printf "module m(input a, input b, output y); assign y = a & b; endmodule\n" > m.v \
    && yosys -q -p "read_verilog m.v; proc; write_json m.json" && test -s m.json \
    && cd / && rm -rf /tmp/s
