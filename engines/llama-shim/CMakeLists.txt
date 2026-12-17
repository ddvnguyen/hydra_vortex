# llama-shim (HYDR-6 / POC1-2)
# Thin C++ shim linking UNMODIFIED upstream libllama.so.
#
# Build on host (RTX 3060, sm_86):
#   cmake -B build -DLLAMA_DIR=/mnt/SSD/llama-cpp-qwen4/bin -DLLAMA_INCLUDE=/path/to/llama.cpp/include -DLLAMA_GGML_INCLUDE=/path/to/llama.cpp/ggml/include
#   cmake --build build
#
# Or direct g++ (see header comment in llama_shim.cpp).

cmake_minimum_required(VERSION 3.20)
project(llama_shim CXX)

set(CMAKE_CXX_STANDARD 20)
set(CMAKE_CXX_STANDARD_REQUIRED ON)

# Paths to upstream llama.cpp (unmodified) headers and prebuilt library.
set(LLAMA_DIR "" CACHE PATH "Directory containing prebuilt libllama.so")
set(LLAMA_INCLUDE "" CACHE PATH "llama.cpp include/ directory (contains llama.h)")
set(LLAMA_GGML_INCLUDE "" CACHE PATH "llama.cpp ggml/include/ directory (contains ggml.h)")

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
    pthread
    rt
)

# Ensure the runtime can find libllama.so
set_target_properties(llama_shim PROPERTIES
    BUILD_RPATH "${LLAMA_DIR}"
    INSTALL_RPATH "${LLAMA_DIR}"
)
