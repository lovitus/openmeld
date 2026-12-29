cmake_minimum_required(VERSION 3.20)
project(openmeld_shell LANGUAGES CXX)

set(CMAKE_CXX_STANDARD 20)
set(CMAKE_CXX_STANDARD_REQUIRED ON)

add_compile_definitions(UNICODE _UNICODE WIN32_LEAN_AND_MEAN NOMINMAX _WIN32_WINNT=0x0A00)

add_library(openmeld_shell SHARED
    src/openmeld_shell.h
    src/d3d11_mf_renderer.cpp
    src/wasapi_audio.cpp
    src/explorer_cloud_mount.cpp
    src/ime_dwm_vcam.cpp
)

target_include_directories(openmeld_shell PRIVATE src)

target_link_libraries(openmeld_shell PRIVATE
    d3d11
    dxgi
    d3dcompiler
    mfplat
    mfuuid
    mf
    strmiids
    ole32
    oleaut32
    uuid
    imm32
    dwmapi
    shell32
    shlwapi
    advapi32
    cldapi
    avrt
    mmdevapi
    user32
    gdi32
    windowsapp
)
