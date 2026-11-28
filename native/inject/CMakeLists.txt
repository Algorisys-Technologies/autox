add_executable(inject inject.c)
set_target_properties(inject PROPERTIES OUTPUT_NAME "rpa-inject-${RPA_ARCH}")
target_link_options(inject PRIVATE -municode -static $<$<CONFIG:Release>:-s>)
target_link_libraries(inject PRIVATE psapi)
