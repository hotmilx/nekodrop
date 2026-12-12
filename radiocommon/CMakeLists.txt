# SPDX-License-Identifier: GPL-2.0-only
# Shared C++20 user-mode radio SDK static libraries (radiocommon + radiocommon_sta).
cmake_minimum_required(VERSION 3.20)
project(radiocommon CXX)

if(TARGET radiocommon)
  return()
endif()

set(CMAKE_CXX_STANDARD 20)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
if(NOT DEFINED CMAKE_MSVC_RUNTIME_LIBRARY)
  set(CMAKE_MSVC_RUNTIME_LIBRARY "MultiThreaded$<$<CONFIG:Debug>:Debug>")
endif()

set(RADIOCOMMON_DEFS UNICODE _UNICODE WIN32_LEAN_AND_MEAN NOMINMAX _CRT_SECURE_NO_WARNINGS)
if(CMAKE_CXX_COMPILER_ID STREQUAL "Clang")
  set(RADIOCOMMON_OPTS /W3 /EHsc -Wno-address-of-packed-member -Wno-gnu-variable-sized-type-not-at-end
      -Wno-zero-length-array -Wno-unused-function -Wno-microsoft-anon-tag)
else()
  set(RADIOCOMMON_OPTS /W3 /EHsc /wd4005 /utf-8)
endif()

add_library(radiocommon STATIC
  src/proxy.cpp
  src/dma.cpp
  src/plat_win.cpp
  src/ccmp.cpp
  src/rx_reorder.cpp
)
target_include_directories(radiocommon PUBLIC
  ${CMAKE_CURRENT_SOURCE_DIR}/include
  ${CMAKE_CURRENT_SOURCE_DIR}/../driver/regproxy
)
target_compile_definitions(radiocommon PRIVATE ${RADIOCOMMON_DEFS})
target_compile_options(radiocommon PRIVATE ${RADIOCOMMON_OPTS})
target_link_libraries(radiocommon PUBLIC setupapi cfgmgr32 bcrypt)

add_library(radiocommon_sta STATIC
  src/wifi_sta.cpp
  src/tap.cpp
  src/crypto.cpp
  src/wpa3.cpp
)
target_compile_definitions(radiocommon_sta PRIVATE ${RADIOCOMMON_DEFS})
target_compile_options(radiocommon_sta PRIVATE ${RADIOCOMMON_OPTS})
target_link_libraries(radiocommon_sta PUBLIC radiocommon bcrypt setupapi)

if(CMAKE_SOURCE_DIR STREQUAL CMAKE_CURRENT_SOURCE_DIR)
  add_executable(radiocommon_selftest tests/radiocommon_selftest.cpp)
  target_compile_options(radiocommon_selftest PRIVATE /W4 /permissive- /utf-8 /UNDEBUG)
  target_link_libraries(radiocommon_selftest PRIVATE radiocommon)
  enable_testing()
  add_test(NAME radiocommon_selftest COMMAND radiocommon_selftest)
endif()
