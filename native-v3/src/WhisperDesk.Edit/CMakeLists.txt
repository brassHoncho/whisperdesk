cmake_minimum_required(VERSION 3.25)
if(POLICY CMP0194)
    cmake_policy(SET CMP0194 OLD)
endif()
project(WhisperDeskEditTemplate LANGUAGES C CXX)

option(WD_EDIT_BUILD_NATIVE "Build the dedicated native local-edit helper and fixtures" OFF)

if(NOT WIN32 OR NOT MSVC OR NOT CMAKE_SIZEOF_VOID_P EQUAL 8)
    message(FATAL_ERROR "Task12c requires x64 MSVC on Windows")
endif()
if(NOT DEFINED LLAMA_SOURCE_DIR OR NOT IS_DIRECTORY "${LLAMA_SOURCE_DIR}")
    message(FATAL_ERROR "LLAMA_SOURCE_DIR must name the pinned local source")
endif()

set(_ggml_options
    GGML_BACKEND_DL GGML_OPENMP GGML_OPENMP_FETCH GGML_CPU_ALL_VARIANTS GGML_CPU_KLEIDIAI GGML_CPU_HBM
    GGML_CCACHE GGML_NATIVE GGML_LTO GGML_ACCELERATE GGML_BLAS GGML_LLAMAFILE
    GGML_CUDA GGML_ET GGML_HIP GGML_METAL GGML_MUSA GGML_RPC
    GGML_VIRTGPU GGML_VIRTGPU_BACKEND GGML_SYCL GGML_VULKAN GGML_WEBGPU
    GGML_ZDNN GGML_OPENCL GGML_HEXAGON GGML_ZENDNN GGML_OPENVINO
    GGML_BUILD_TESTS GGML_BUILD_EXAMPLES)
file(READ "${LLAMA_SOURCE_DIR}/ggml/CMakeLists.txt" _ggml_project)
foreach(_option IN LISTS _ggml_options)
    string(FIND "${_ggml_project}" "option(${_option}" _option_index)
    if(_option_index EQUAL -1)
        message(FATAL_ERROR "Pinned ggml option missing: ${_option}")
    endif()
    set(${_option} OFF CACHE BOOL "WhisperDesk locked option" FORCE)
endforeach()
file(READ "${LLAMA_SOURCE_DIR}/ggml/src/CMakeLists.txt" _ggml_backend_project)
foreach(_cann_guard IN ITEMS
    "function(ggml_add_backend backend)"
    "string(TOUPPER \"GGML_\${backend}\" backend_id)"
    "if (\${backend_id})"
    "ggml_add_backend(CANN)")
    string(FIND "${_ggml_backend_project}" "${_cann_guard}" _cann_guard_index)
    if(_cann_guard_index EQUAL -1)
        message(FATAL_ERROR "Pinned dynamic GGML_CANN guard differs: ${_cann_guard}")
    endif()
endforeach()
set(GGML_CANN OFF CACHE BOOL "WhisperDesk locked dynamic backend guard" FORCE)
set(BUILD_SHARED_LIBS OFF CACHE BOOL "WhisperDesk static closure" FORCE)
set(FETCHCONTENT_FULLY_DISCONNECTED ON CACHE BOOL "WhisperDesk offline build" FORCE)
set(CMAKE_MSVC_RUNTIME_LIBRARY MultiThreaded)

if(WD_EDIT_BUILD_NATIVE)
    set(GGML_CPU ON CACHE BOOL "WhisperDesk static CPU backend" FORCE)
    foreach(_isa IN ITEMS SSE42 AVX AVX_VNNI AVX2 BMI2 AVX512 AVX512_VBMI AVX512_VNNI AVX512_BF16)
        set(GGML_${_isa} OFF CACHE BOOL "WhisperDesk portable x64 baseline" FORCE)
    endforeach()
    foreach(_option IN ITEMS
        LLAMA_USE_SYSTEM_GGML LLAMA_BUILD_COMMON LLAMA_BUILD_TESTS LLAMA_BUILD_TOOLS
        LLAMA_BUILD_EXAMPLES LLAMA_BUILD_SERVER LLAMA_BUILD_APP LLAMA_BUILD_UI
        LLAMA_USE_PREBUILT_UI LLAMA_TOOLS_INSTALL LLAMA_TESTS_INSTALL LLAMA_OPENSSL
        LLAMA_SUBPROCESS LLAMA_LLGUIDANCE LLAMA_BUILD_MTMD)
        set(${_option} OFF CACHE BOOL "WhisperDesk native helper closure" FORCE)
    endforeach()
    add_subdirectory("${LLAMA_SOURCE_DIR}" "${CMAKE_BINARY_DIR}/llama" EXCLUDE_FROM_ALL)
else()
    set(GGML_CPU OFF CACHE BOOL "Task12c template-only closure" FORCE)
    add_subdirectory("${LLAMA_SOURCE_DIR}/ggml" "${CMAKE_BINARY_DIR}/ggml" EXCLUDE_FROM_ALL)
endif()
if(NOT TARGET ggml-base)
    message(FATAL_ERROR "Pinned ggml-base target is unavailable")
endif()
if(GGML_CANN OR TARGET ggml-cann)
    message(FATAL_ERROR "Pinned CANN backend was unexpectedly enabled")
endif()
foreach(_option IN LISTS _ggml_options)
    if(${_option})
        message(FATAL_ERROR "Pinned ggml option unexpectedly enabled: ${_option}")
    endif()
endforeach()
if(WD_EDIT_BUILD_NATIVE AND (NOT GGML_CPU OR NOT TARGET llama OR NOT TARGET ggml-cpu))
    message(FATAL_ERROR "Pinned static llama/CPU targets are unavailable")
endif()

set(_fixture "${CMAKE_CURRENT_SOURCE_DIR}/../../tests/WhisperDesk.Edit.TemplateTests/qwen35-profile.json")
if(NOT EXISTS "${_fixture}")
    message(FATAL_ERROR "Task12c fixture is missing")
endif()
file(READ "${_fixture}" _fixture_hex HEX)
string(REGEX REPLACE "([0-9a-fA-F][0-9a-fA-F])" "0x\\1," _fixture_bytes "${_fixture_hex}")
file(WRITE "${CMAKE_CURRENT_BINARY_DIR}/qwen35_fixture.generated.h"
    "#pragma once\n#include <cstddef>\n#include <cstdint>\n"
    "inline constexpr std::uint8_t kQwen35FixtureJson[] = {${_fixture_bytes}};\n"
    "inline constexpr std::size_t kQwen35FixtureJsonBytes = sizeof(kQwen35FixtureJson);\n")

file(READ "${_fixture}" _fixture_json)
string(JSON _policy_count LENGTH "${_fixture_json}" selected_tokens)
if(NOT _policy_count EQUAL 276)
    message(FATAL_ERROR "Accepted Qwen policy must contain exactly 276 selected tokens")
endif()
set(_policy_entries "")
math(EXPR _policy_last "${_policy_count} - 1")
foreach(_policy_index RANGE 0 ${_policy_last})
    string(JSON _policy_id GET "${_fixture_json}" selected_tokens ${_policy_index} id)
    string(JSON _policy_type GET "${_fixture_json}" selected_tokens ${_policy_index} type)
    string(JSON _policy_text GET "${_fixture_json}" selected_tokens ${_policy_index} text)
    math(EXPR _policy_expected_id "248044 + ${_policy_index}")
    if(NOT _policy_id EQUAL _policy_expected_id)
        message(FATAL_ERROR "Accepted Qwen policy token IDs are not ordinal at index ${_policy_index}")
    endif()
    if(_policy_id GREATER_EQUAL 248077)
        set(_policy_expected_type 5)
    elseif(_policy_id EQUAL 248058 OR _policy_id EQUAL 248059 OR
        (_policy_id GREATER_EQUAL 248066 AND _policy_id LESS_EQUAL 248069))
        set(_policy_expected_type 4)
    else()
        set(_policy_expected_type 3)
    endif()
    if(NOT _policy_type EQUAL _policy_expected_type)
        message(FATAL_ERROR "Accepted Qwen policy token type differs at ID ${_policy_id}")
    endif()
    string(REPLACE "\\" "\\\\" _policy_text "${_policy_text}")
    string(REPLACE "\"" "\\\"" _policy_text "${_policy_text}")
    string(APPEND _policy_entries "    {${_policy_id}, ${_policy_type}, \"${_policy_text}\"},\n")
endforeach()
file(WRITE "${CMAKE_CURRENT_BINARY_DIR}/local_edit_policy.generated.h"
    "#pragma once\n#include <array>\n#include <cstdint>\n#include <string_view>\n"
    "struct WdEditPolicyEntry final { std::int32_t id; std::int32_t type; std::string_view text; };\n"
    "inline constexpr std::array<WdEditPolicyEntry, 276> kQwen35Policy = {{\n${_policy_entries}}};\n")

add_library(WhisperDesk.Edit.Template STATIC
    LocalEditTemplate.cpp
    LocalEditTemplate.h
    "${LLAMA_SOURCE_DIR}/common/jinja/lexer.cpp"
    "${LLAMA_SOURCE_DIR}/common/jinja/parser.cpp"
    "${LLAMA_SOURCE_DIR}/common/jinja/runtime.cpp"
    "${LLAMA_SOURCE_DIR}/common/jinja/value.cpp"
    "${LLAMA_SOURCE_DIR}/common/jinja/string.cpp"
    "${LLAMA_SOURCE_DIR}/common/unicode.cpp"
    "${LLAMA_SOURCE_DIR}/common/json.cpp")
target_compile_features(WhisperDesk.Edit.Template PUBLIC cxx_std_17)
target_compile_definitions(WhisperDesk.Edit.Template PRIVATE GGML_STATIC)
target_include_directories(WhisperDesk.Edit.Template
    PUBLIC "${CMAKE_CURRENT_SOURCE_DIR}"
    PRIVATE
        "${LLAMA_SOURCE_DIR}/common"
        "${LLAMA_SOURCE_DIR}/ggml/include"
        "${LLAMA_SOURCE_DIR}/vendor")
target_link_libraries(WhisperDesk.Edit.Template PUBLIC ggml-base bcrypt)

add_executable(WhisperDesk.Edit.TemplateTests
    "${CMAKE_CURRENT_SOURCE_DIR}/../../tests/WhisperDesk.Edit.TemplateTests/main.cpp")
target_compile_features(WhisperDesk.Edit.TemplateTests PRIVATE cxx_std_17)
target_compile_definitions(WhisperDesk.Edit.TemplateTests PRIVATE GGML_STATIC)
target_include_directories(WhisperDesk.Edit.TemplateTests PRIVATE
    "${CMAKE_CURRENT_BINARY_DIR}"
    "${LLAMA_SOURCE_DIR}/common"
    "${LLAMA_SOURCE_DIR}/ggml/include"
    "${LLAMA_SOURCE_DIR}/vendor")
target_link_libraries(WhisperDesk.Edit.TemplateTests PRIVATE WhisperDesk.Edit.Template)

if(WD_EDIT_BUILD_NATIVE)
    set(_native_sources
        LocalEditWire.cpp LocalEditWire.h
        LocalEditAttempt.cpp LocalEditAttempt.h)
    foreach(_source IN LISTS _native_sources)
        if(NOT EXISTS "${CMAKE_CURRENT_SOURCE_DIR}/${_source}")
            message(FATAL_ERROR "Task12d native source is missing: ${_source}")
        endif()
    endforeach()

    set(_owned_identity_files
        "${CMAKE_CURRENT_SOURCE_DIR}/CMakeLists.txt"
        "${CMAKE_CURRENT_SOURCE_DIR}/LocalEditWire.h"
        "${CMAKE_CURRENT_SOURCE_DIR}/LocalEditWire.cpp"
        "${CMAKE_CURRENT_SOURCE_DIR}/LocalEditAttempt.h"
        "${CMAKE_CURRENT_SOURCE_DIR}/LocalEditAttempt.cpp"
        "${CMAKE_CURRENT_SOURCE_DIR}/main.cpp"
        "${CMAKE_CURRENT_SOURCE_DIR}/../WhisperDesk.Core/WindowsLocalEditPeer.cs"
        "${CMAKE_CURRENT_SOURCE_DIR}/../WhisperDesk.Core/LocalEditDeveloperRuntime.cs"
        "${CMAKE_CURRENT_SOURCE_DIR}/../WhisperDesk.Core/OwnedChildPrivatePipe.cs"
        "${CMAKE_CURRENT_SOURCE_DIR}/../../tests/WhisperDesk.Edit.NativeTests/main.cpp"
        "${CMAKE_CURRENT_SOURCE_DIR}/../../tests/WhisperDesk.Core.Tests/LocalEditNativeIntegrationTests.cs"
        "${CMAKE_CURRENT_SOURCE_DIR}/../../tests/WhisperDesk.Core.Tests/OwnedChildPrivatePipeTests.cs"
        "${CMAKE_CURRENT_SOURCE_DIR}/../../tests/WhisperDesk.Core.Tests/WhisperDesk.Core.Tests.csproj"
        "${CMAKE_CURRENT_SOURCE_DIR}/../WhisperDesk.Core/WhisperDesk.Core.csproj"
        "${CMAKE_CURRENT_SOURCE_DIR}/../../tests/fixtures/local-edit-native.json"
        "${CMAKE_CURRENT_SOURCE_DIR}/../../tests/WhisperDesk.Edit.TemplateTests/qwen35-profile.json"
        "${CMAKE_CURRENT_SOURCE_DIR}/../../scripts/test-local-edit-native.ps1"
        "${CMAKE_CURRENT_SOURCE_DIR}/LocalEditTemplate.h"
        "${CMAKE_CURRENT_SOURCE_DIR}/LocalEditTemplate.cpp")
    set(_source_input_manifest "")
    foreach(_source IN LISTS _owned_identity_files)
        file(SIZE "${_source}" _source_bytes)
        file(SHA256 "${_source}" _source_sha)
        string(TOLOWER "${_source_sha}" _source_sha)
        file(RELATIVE_PATH _source_relative "${CMAKE_CURRENT_SOURCE_DIR}/../../.." "${_source}")
        string(REPLACE "\\" "/" _source_relative "${_source_relative}")
        string(APPEND _source_input_manifest "${_source_relative}|${_source_bytes}|${_source_sha}\n")
    endforeach()
    string(SHA256 WD_EDIT_SOURCE_INPUT_SHA256 "${_source_input_manifest}")
    set(_identity_input
        "source_input_sha256=${WD_EDIT_SOURCE_INPUT_SHA256}\ncommit=5266f24da75dc449bd56cbed7addb9c8e4a6a73e\nfixture=0e609257ee466e798e94679721e68a3093794e7fd356110f00d43cbb2eda93e6\ncompiler=${CMAKE_CXX_COMPILER_ID}-${CMAKE_CXX_COMPILER_VERSION}\nflags=static-crt;cpu-only;portable-x64;dependentloadflag-800\n")
    string(SHA256 WD_EDIT_BUILD_IDENTITY "${_identity_input}")
    file(WRITE "${CMAKE_CURRENT_BINARY_DIR}/local-edit-source-input.manifest"
        "schema=whisperdesk-local-edit-source-input-v1\n${_source_input_manifest}source_input_sha256=${WD_EDIT_SOURCE_INPUT_SHA256}\n")
    file(WRITE "${CMAKE_CURRENT_BINARY_DIR}/local_edit_build.generated.h"
        "#pragma once\n#define WD_EDIT_ENGINE_COMMIT_HEX \"5266f24da75dc449bd56cbed7addb9c8e4a6a73e\"\n#define WD_EDIT_BUILD_IDENTITY_HEX \"${WD_EDIT_BUILD_IDENTITY}\"\n")
    file(WRITE "${CMAKE_CURRENT_BINARY_DIR}/local-edit-build-input.txt" "${_identity_input}build_identity=${WD_EDIT_BUILD_IDENTITY}\n")

    add_library(WhisperDesk.Edit.Native STATIC ${_native_sources})
    target_compile_features(WhisperDesk.Edit.Native PUBLIC cxx_std_17)
    target_compile_definitions(WhisperDesk.Edit.Native PRIVATE GGML_STATIC UNICODE _UNICODE WIN32_LEAN_AND_MEAN NOMINMAX)
    target_include_directories(WhisperDesk.Edit.Native PUBLIC
        "${CMAKE_CURRENT_SOURCE_DIR}"
        "${CMAKE_CURRENT_BINARY_DIR}"
        "${LLAMA_SOURCE_DIR}/include"
        "${LLAMA_SOURCE_DIR}/ggml/include")
    target_link_libraries(WhisperDesk.Edit.Native PUBLIC
        WhisperDesk.Edit.Template llama ggml ggml-base ggml-cpu bcrypt advapi32)

    add_library(WhisperDesk.Edit.NativeTestSeams STATIC ${_native_sources})
    target_compile_features(WhisperDesk.Edit.NativeTestSeams PUBLIC cxx_std_17)
    target_compile_definitions(WhisperDesk.Edit.NativeTestSeams PRIVATE
        WD_EDIT_NATIVE_TESTS=1 GGML_STATIC UNICODE _UNICODE WIN32_LEAN_AND_MEAN NOMINMAX)
    target_include_directories(WhisperDesk.Edit.NativeTestSeams PUBLIC
        "${CMAKE_CURRENT_SOURCE_DIR}"
        "${CMAKE_CURRENT_BINARY_DIR}"
        "${LLAMA_SOURCE_DIR}/include"
        "${LLAMA_SOURCE_DIR}/ggml/include")
    target_link_libraries(WhisperDesk.Edit.NativeTestSeams PUBLIC
        WhisperDesk.Edit.Template llama ggml ggml-base ggml-cpu bcrypt advapi32)

    add_library(WhisperDesk.Edit.Wire STATIC LocalEditWire.cpp LocalEditWire.h)
    target_compile_features(WhisperDesk.Edit.Wire PUBLIC cxx_std_17)
    target_compile_definitions(WhisperDesk.Edit.Wire PRIVATE UNICODE _UNICODE WIN32_LEAN_AND_MEAN NOMINMAX)
    target_include_directories(WhisperDesk.Edit.Wire PUBLIC "${CMAKE_CURRENT_SOURCE_DIR}")
    target_link_libraries(WhisperDesk.Edit.Wire PUBLIC bcrypt)

    add_executable(WhisperDesk.Edit main.cpp)
    target_compile_features(WhisperDesk.Edit PRIVATE cxx_std_17)
    target_compile_definitions(WhisperDesk.Edit PRIVATE GGML_STATIC UNICODE _UNICODE WIN32_LEAN_AND_MEAN NOMINMAX)
    target_include_directories(WhisperDesk.Edit PRIVATE "${CMAKE_CURRENT_BINARY_DIR}")
    target_link_libraries(WhisperDesk.Edit PRIVATE WhisperDesk.Edit.Native)

    set(_native_test_main "${CMAKE_CURRENT_SOURCE_DIR}/../../tests/WhisperDesk.Edit.NativeTests/main.cpp")
    add_executable(WhisperDesk.Edit.NativeTests "${_native_test_main}")
    target_compile_features(WhisperDesk.Edit.NativeTests PRIVATE cxx_std_17)
    target_compile_definitions(WhisperDesk.Edit.NativeTests PRIVATE WD_EDIT_NATIVE_TESTS=1)
    target_include_directories(WhisperDesk.Edit.NativeTests PRIVATE
        "${LLAMA_SOURCE_DIR}/src"
        "${LLAMA_SOURCE_DIR}/common")
    target_link_libraries(WhisperDesk.Edit.NativeTests PRIVATE WhisperDesk.Edit.NativeTestSeams)

    add_executable(WhisperDesk.Edit.SyntheticHelper "${_native_test_main}")
    target_compile_features(WhisperDesk.Edit.SyntheticHelper PRIVATE cxx_std_17)
    target_compile_definitions(WhisperDesk.Edit.SyntheticHelper PRIVATE WD_EDIT_SYNTHETIC_HELPER=1)
    target_link_libraries(WhisperDesk.Edit.SyntheticHelper PRIVATE WhisperDesk.Edit.Wire)

    foreach(_target IN ITEMS WhisperDesk.Edit WhisperDesk.Edit.NativeTests WhisperDesk.Edit.SyntheticHelper)
        target_link_options(${_target} PRIVATE "/DEPENDENTLOADFLAG:0x800" "/INCREMENTAL:NO")
    endforeach()
endif()
