add_library(gdihook SHARED gdihook.cpp)
set_target_properties(gdihook PROPERTIES PREFIX "" OUTPUT_NAME "rpa-gdihook-${RPA_ARCH}")
target_link_libraries(gdihook PRIVATE minhook gdi32 user32)
target_compile_options(gdihook PRIVATE -Wall -Wextra -Wno-unused-parameter -Wno-cast-function-type)
# Fully static: the DLL is injected into arbitrary processes, so it must not depend on mingw runtime DLLs.
# --kill-at exports the stdcall GdiHook_InstallThread undecorated on x86 (no @4 suffix).
target_link_options(gdihook PRIVATE -static -static-libgcc -static-libstdc++ -Wl,--kill-at $<$<CONFIG:Release>:-s>)
