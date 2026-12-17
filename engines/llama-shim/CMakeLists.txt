# llama-shim (HYDR-6 / POC1-2)
# Thin C++ shim linking UNMODIFIED upstream libllama.so.
#
# Build on host (RTX 3060, sm_86):
#   cmake -B build -DLLAMA_DIR=/mnt/SSD/llama-cpp-qwen4/bin -DLLAMA_INCLUDE=<llama>/include -DLLAMA_GGML_INCLUDE=<llama>/ggml/include
#   cmake --build build
#
# Or direct g++ (see header comment in llama_shim.cpp).
#
# NOTE: Use -Wl,--disable-new-dtags to emit DT_RPATH (not DT_RUNPATH). The
# dynamic linker does NOT propagate DT_RUNPATH to transitive dependencies, so
# libllama.so's own libggml*.so lookups would fail with RUNPATH alone.

cmake_minimum_required(VERSION 3.20)
project(llama_shim CXX)

set(CMAKE_CXX_STANDARD 20)
set(CMAKE_CXX_STANDARD_REQUIRED ON)

set(LLAMA_DIR "" CACHE PATH "Directory containing prebuilt libllama.so")
set(LLAMA_INCLUDE "" CACHE PATH "llama.cpp include/ directory (contains llama.h)")
set(LLAMA_GGML_INCLUDE "" CACHE PATH "llama.cpp ggml/include/ directory (contains ggml.h)")
set(CUDA_LIB_DIR "" CACHE PATH "Directory containing libcudart.so (needed by libggml-cuda)")

if(NOT LLAMA_DIR OR NOT LLAMA_INCLUDE OR NOT LLAMA_GGML_INCLUDE)
    message(FATAL_ERROR "Set -DLLAMA_DIR, -DLLAMA_INCLUDE, -DLLAMA_GGML_INCLUDE")
endif()

add_executable(llama_shim llama_shim.cpp)

target_include_directories(llama_shim PRIVATE
    ${CMAKE_CURRENT_SOURCE_DIR}/../common
    ${LLAMA_INCLUDE}
    ${LLAMA_GGML_INCLUDE}
)

target_link_libraries(llama_shim PRIVATE
    ${LLAMA_DIR}/libllama.so
    ${LLAMA_DIR}/libggml.so
    ${LLAMA_DIR}/libggml-base.so
    ${LLAMA_DIR}/libggml-cpu.so
    pthread
    rt
)

target_link_options(llama_shim PRIVATE
    "LINKER:--disable-new-dtags"
    "LINKER:-rpath,${LLAMA_DIR}"
)

if(CUDA_LIB_DIR)
    target_link_options(llama_shim PRIVATE "LINKER:-rpath,${CUDA_LIB_DIR}")
endif()
