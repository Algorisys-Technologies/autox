add_executable(fixture-win32 WIN32 main.c)
set_target_properties(fixture-win32 PROPERTIES OUTPUT_NAME "fixture-win32-${RPA_ARCH}")
target_link_options(fixture-win32 PRIVATE -municode -static $<$<CONFIG:Release>:-s>)
target_link_libraries(fixture-win32 PRIVATE gdi32 user32)
