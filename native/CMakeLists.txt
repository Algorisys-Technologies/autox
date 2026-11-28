cmake_minimum_required(VERSION 3.20)
project(rpa_native C CXX)

set(CMAKE_CXX_STANDARD 20)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
if(NOT RPA_ARCH)
  message(FATAL_ERROR "Use a toolchain file: -DCMAKE_TOOLCHAIN_FILE=native/cmake/mingw-x86.cmake (or -x64)")
endif()

include(FetchContent)
FetchContent_Declare(minhook
  GIT_REPOSITORY https://github.com/TsudaKageyu/minhook.git
  GIT_TAG        c3fcafdc10146beb5919319d0683e44e3c30d537   # v1.3.4
  EXCLUDE_FROM_ALL)
FetchContent_MakeAvailable(minhook)

add_subdirectory(gdihook)
add_subdirectory(inject)
add_subdirectory(${CMAKE_CURRENT_SOURCE_DIR}/../fixtures/win32-form ${CMAKE_CURRENT_BINARY_DIR}/fixtures/win32-form)
