cmake_minimum_required(VERSION 3.16)
project(rl_swarm_onnx_runner LANGUAGES CXX)

set(CMAKE_CXX_STANDARD 17)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
set(CMAKE_CXX_EXTENSIONS OFF)

# 1. Locate libonnxruntime shared library (system path, explicit override, or active Python onnxruntime)
set(ONNXRUNTIME_LIB "" CACHE FILEPATH "Path to libonnxruntime.so / libonnxruntime.dylib")
if(NOT ONNXRUNTIME_LIB)
    find_library(ONNXRUNTIME_LIB NAMES onnxruntime)
endif()
if(NOT ONNXRUNTIME_LIB)
    set(Python3_FIND_STRATEGY LOCATION)
    find_package(Python3 COMPONENTS Interpreter QUIET)
    if(Python3_FOUND)
        execute_process(
            COMMAND "${Python3_EXECUTABLE}" -c
                "import onnxruntime, pathlib; libs = sorted((pathlib.Path(onnxruntime.__file__).parent / 'capi').glob('libonnxruntime.so*')); print(libs[0] if libs else '')"
            OUTPUT_VARIABLE _PY_ORT_LIB
            OUTPUT_STRIP_TRAILING_WHITESPACE
            ERROR_QUIET
        )
        if(_PY_ORT_LIB AND EXISTS "${_PY_ORT_LIB}")
            set(ONNXRUNTIME_LIB "${_PY_ORT_LIB}")
        endif()
    endif()
endif()

if(NOT ONNXRUNTIME_LIB)
    message(FATAL_ERROR "libonnxruntime not found. Install onnxruntime (pip install onnxruntime) or pass -DONNXRUNTIME_LIB=/path/to/libonnxruntime.so")
endif()
message(STATUS "Using ONNX Runtime library: ${ONNXRUNTIME_LIB}")

# 2. Locate onnxruntime_c_api.h (system include or auto-downloaded official MIT header)
set(ONNXRUNTIME_INCLUDE_DIR "" CACHE PATH "Directory containing onnxruntime_c_api.h")
if(NOT ONNXRUNTIME_INCLUDE_DIR)
    find_path(ONNXRUNTIME_INCLUDE_DIR
        NAMES onnxruntime_c_api.h
        PATH_SUFFIXES onnxruntime onnxruntime/core/session
    )
endif()
if(NOT ONNXRUNTIME_INCLUDE_DIR)
    set(_GEN_INC_DIR "${CMAKE_BINARY_DIR}/ort_include")
    set(_GEN_HDR "${_GEN_INC_DIR}/onnxruntime_c_api.h")
    if(NOT EXISTS "${_GEN_HDR}")
        file(MAKE_DIRECTORY "${_GEN_INC_DIR}")
        message(STATUS "Downloading official standalone onnxruntime_c_api.h (v1.18.1, MIT)...")
        file(DOWNLOAD
            "https://raw.githubusercontent.com/microsoft/onnxruntime/v1.18.1/include/onnxruntime/core/session/onnxruntime_c_api.h"
            "${_GEN_HDR}"
            SHOW_PROGRESS
            STATUS _DL_STATUS
        )
        list(GET _DL_STATUS 0 _DL_CODE)
        if(NOT _DL_CODE EQUAL 0)
            message(FATAL_ERROR "Failed to download onnxruntime_c_api.h: ${_DL_STATUS}")
        endif()
    endif()
    set(ONNXRUNTIME_INCLUDE_DIR "${_GEN_INC_DIR}")
endif()

add_executable(cuas_onnx_runner main.cpp)
target_include_directories(cuas_onnx_runner PRIVATE "${ONNXRUNTIME_INCLUDE_DIR}")
target_link_libraries(cuas_onnx_runner PRIVATE "${ONNXRUNTIME_LIB}")
target_compile_options(cuas_onnx_runner PRIVATE -O3 -Wall -Wextra -Wpedantic)

get_filename_component(_ORT_LIB_DIR "${ONNXRUNTIME_LIB}" DIRECTORY)
# Pip wheels ship libonnxruntime.so.<ver> without the SONAME symlink libonnxruntime.so.1
if(UNIX AND NOT APPLE AND NOT EXISTS "${_ORT_LIB_DIR}/libonnxruntime.so.1")
    file(CREATE_LINK "${ONNXRUNTIME_LIB}" "${CMAKE_BINARY_DIR}/libonnxruntime.so.1" SYMBOLIC)
endif()
set_target_properties(cuas_onnx_runner PROPERTIES
    BUILD_RPATH "${CMAKE_BINARY_DIR};${_ORT_LIB_DIR}"
    INSTALL_RPATH "${CMAKE_BINARY_DIR};${_ORT_LIB_DIR}"
)
