# kvfpga, the virtual FPGA core (docs/KVFPGA.md), as a shared library for Kmila on the PC (P/Invoke from
# host/Kmila.Hardware/Fpga/NativeFpga.cs). The firmware builds the same sources through PlatformIO (library.json).
cmake_minimum_required(VERSION 3.16)
project(kvfpga LANGUAGES CXX)

set(CMAKE_CXX_STANDARD 11)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
set(CMAKE_CXX_EXTENSIONS OFF)
set(CMAKE_CXX_VISIBILITY_PRESET hidden)
if(NOT CMAKE_BUILD_TYPE)
  set(CMAKE_BUILD_TYPE Release)
endif()

add_library(kvfpga SHARED src/kvfpga.cpp src/kvfpga_blocks.cpp src/kvfpga_record.cpp)
# The library lands in the build folder itself, also with multi-configuration generators (Visual Studio, Xcode): the
# MSBuild target of host/Kmila.Hardware copies it from there.
set_target_properties(kvfpga PROPERTIES
  LIBRARY_OUTPUT_DIRECTORY $<1:${CMAKE_BINARY_DIR}>
  RUNTIME_OUTPUT_DIRECTORY $<1:${CMAKE_BINARY_DIR}>)
target_include_directories(kvfpga PUBLIC include)
target_compile_definitions(kvfpga PRIVATE KVFPGA_SHARED)
if(MSVC)
  target_compile_options(kvfpga PRIVATE /W4)
else()
  target_compile_options(kvfpga PRIVATE -Wall -Wextra -Wpedantic -Wshadow)
endif()
