cmake_minimum_required(VERSION 3.22)

option(QUEST "Build for quest" ON)

# Globals
# Reactive's components rely on deducing this
set(CMAKE_CXX_STANDARD 23)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
set(CMAKE_EXPORT_COMPILE_COMMANDS TRUE)

set(SOURCE_DIR ${CMAKE_CURRENT_SOURCE_DIR}/src)
set(INCLUDE_DIR ${CMAKE_CURRENT_SOURCE_DIR}/include)
set(REACTIVE_DIR ${CMAKE_CURRENT_SOURCE_DIR}/vendor/reactive)
set(YOGA_DIR ${CMAKE_CURRENT_SOURCE_DIR}/vendor/yoga)
set(WSLAY_DIR ${CMAKE_CURRENT_SOURCE_DIR}/vendor/wslay)

add_compile_options(-frtti -fexceptions -fvisibility=hidden -fPIE -fPIC)
# Reactive props are designated initializers in any order, like the C# object initializers they mirror
add_compile_options(-Wno-reorder-init-list)
add_compile_definitions(USE_CODEGEN_FIELDS)

# Include. Include order matters!
include(${CMAKE_CURRENT_SOURCE_DIR}/cmake/utils.cmake)
include(${CMAKE_CURRENT_SOURCE_DIR}/cmake/qpm.cmake)

if(${CMAKE_BUILD_TYPE} STREQUAL "RELEASE" OR ${CMAKE_BUILD_TYPE} STREQUAL "RelWithDebInfo" OR ${CMAKE_BUILD_TYPE} STREQUAL "MinSizeRel")
        # Better optimizations
        add_compile_options(-O3)

        # LTO
        set(CMAKE_INTERPROCEDURAL_OPTIMIZATION TRUE)
        add_compile_options(-flto)
endif()

if(${CMAKE_BUILD_TYPE} STREQUAL "DEBUG" OR ${CMAKE_BUILD_TYPE} STREQUAL "RelWithDebInfo")
        add_compile_options(-g)
endif()

# Targets
if(QUEST)
        include(${CMAKE_CURRENT_SOURCE_DIR}/cmake/targets/quest.cmake)
endif()

# Post build
include(${CMAKE_CURRENT_SOURCE_DIR}/cmake/strip.cmake)

# stop symbols leaking
# TODO: Fix
# add_link_options(-Wl, --exclude-libs, ALL)
project( TAStandalone
        VERSION ${PACKAGE_VERSION})

add_compile_definitions(MOD_ID="${CMAKE_PROJECT_NAME}")
add_compile_definitions(VERSION="${CMAKE_PROJECT_VERSION}")

# Set COMPILE_ID for qpm purposes
set(COMPILE_ID ${CMAKE_PROJECT_NAME})

# recursively get all src files
RECURSE_FILES(cpp_file_list ${SOURCE_DIR}/*.cpp)
RECURSE_FILES(c_file_list ${SOURCE_DIR}/*.c)
list(APPEND c_file_list ${INCLUDE_DIR}/zip/src/zip.c)
RECURSE_FILES(reactive_cpp_file_list ${REACTIVE_DIR}/src/*.cpp)
list(APPEND cpp_file_list ${reactive_cpp_file_list})

add_library(
        ${CMAKE_PROJECT_NAME}
        SHARED
        ${cpp_file_list}
        ${c_file_list}
)

# for inline hook
target_link_libraries(${CMAKE_PROJECT_NAME} PRIVATE -llog)
target_link_libraries(${CMAKE_PROJECT_NAME} PRIVATE -lz)

target_include_directories(${CMAKE_PROJECT_NAME} PRIVATE ${INCLUDE_DIR})
target_include_directories(${CMAKE_PROJECT_NAME} PRIVATE ${SHARED_DIR})
target_include_directories(${CMAKE_PROJECT_NAME} PRIVATE ${EXTERN_DIR}/includes/${CODEGEN_ID}/include)
target_include_directories(${CMAKE_PROJECT_NAME} PRIVATE ${INCLUDE_DIR}/zip/src)
target_include_directories(${CMAKE_PROJECT_NAME} PRIVATE ${REACTIVE_DIR}/shared)
target_include_directories(${CMAKE_PROJECT_NAME} PRIVATE ${REACTIVE_DIR}/src)

# Yoga, Reactive's flexbox engine, built as a static lib and linked in
add_subdirectory(${YOGA_DIR}/yoga ${CMAKE_CURRENT_BINARY_DIR}/yoga)
target_link_libraries(${CMAKE_PROJECT_NAME} PRIVATE yogacore)

# wslay, the WebSocket framing for the connection to the TA server, built as a static lib and linked in.
# Its upstream build only generates wslayver.h and config.h; the one is checked in and the other replaced by these defines
add_library(ta_wslay STATIC
        ${WSLAY_DIR}/lib/wslay_event.c
        ${WSLAY_DIR}/lib/wslay_frame.c
        ${WSLAY_DIR}/lib/wslay_net.c
        ${WSLAY_DIR}/lib/wslay_queue.c
        ${WSLAY_DIR}/lib/wslay_stack.c
)
set_target_properties(ta_wslay PROPERTIES C_STANDARD 99)
target_compile_definitions(ta_wslay PRIVATE HAVE_ARPA_INET_H HAVE_NETINET_IN_H)
target_include_directories(ta_wslay PUBLIC ${WSLAY_DIR}/lib/includes)
target_link_libraries(${CMAKE_PROJECT_NAME} PRIVATE ta_wslay)

# Reactive's resource bundle, embedded as _binary_reactive_bundle_start/_end
set(REACTIVE_BUNDLE_OBJECT ${CMAKE_CURRENT_BINARY_DIR}/binaryAssets/reactive.bundle.o)
add_custom_command(
        OUTPUT ${REACTIVE_BUNDLE_OBJECT}
        COMMAND ${CMAKE_COMMAND} -E make_directory ${CMAKE_CURRENT_BINARY_DIR}/binaryAssets
        COMMAND ${CMAKE_OBJCOPY} reactive.bundle ${REACTIVE_BUNDLE_OBJECT} --input-target binary --output-target elf64-aarch64
        DEPENDS ${REACTIVE_DIR}/assets/reactive.bundle
        WORKING_DIRECTORY ${REACTIVE_DIR}/assets
)
add_library(reactive_assets OBJECT ${REACTIVE_BUNDLE_OBJECT})
set_target_properties(reactive_assets PROPERTIES LINKER_LANGUAGE CXX)
target_link_libraries(${CMAKE_PROJECT_NAME} PRIVATE reactive_assets ${REACTIVE_BUNDLE_OBJECT})

# beatsaber hook inline hook

RECURSE_FILES(src_inline_hook_beatsaber_hook_local_extra_c ${EXTERN_DIR}/includes/beatsaber-hook/shared/inline-hook/*.c)
RECURSE_FILES(src_inline_hook_beatsaber_hook_local_extra_cpp ${EXTERN_DIR}/includes/beatsaber-hook/shared/inline-hook/*.cpp)

target_sources(${COMPILE_ID} PRIVATE ${src_inline_hook_beatsaber_hook_local_extra_c})
target_sources(${COMPILE_ID} PRIVATE ${src_inline_hook_beatsaber_hook_local_extra_cpp})
