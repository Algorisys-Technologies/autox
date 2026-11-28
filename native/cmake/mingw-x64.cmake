# Cross-compile for Windows x64 from Linux with mingw-w64 (Ubuntu: apt install mingw-w64).
set(CMAKE_SYSTEM_NAME Windows)
set(CMAKE_SYSTEM_PROCESSOR x86_64)
set(RPA_ARCH x64 CACHE STRING "" FORCE)

# Optional: MINGW_ROOT=/path/to/usr for a toolchain that is not installed system-wide.
set(_root "/usr")
if(DEFINED ENV{MINGW_ROOT})
  set(_root "$ENV{MINGW_ROOT}")
endif()

# Prefer the -posix thread model (std::thread, std::mutex). Versioned names cover unpacked toolchains without update-alternatives.
find_program(CMAKE_C_COMPILER   NAMES x86_64-w64-mingw32-gcc-posix x86_64-w64-mingw32-gcc-13-posix x86_64-w64-mingw32-gcc-14-posix x86_64-w64-mingw32-gcc HINTS ${_root}/bin REQUIRED)
find_program(CMAKE_CXX_COMPILER NAMES x86_64-w64-mingw32-g++-posix x86_64-w64-mingw32-g++-13-posix x86_64-w64-mingw32-g++-14-posix x86_64-w64-mingw32-g++ HINTS ${_root}/bin REQUIRED)
find_program(CMAKE_RC_COMPILER  NAMES x86_64-w64-mingw32-windres HINTS ${_root}/bin REQUIRED)

set(CMAKE_FIND_ROOT_PATH ${_root}/x86_64-w64-mingw32)
set(CMAKE_FIND_ROOT_PATH_MODE_PROGRAM NEVER)
set(CMAKE_FIND_ROOT_PATH_MODE_LIBRARY ONLY)
set(CMAKE_FIND_ROOT_PATH_MODE_INCLUDE ONLY)
