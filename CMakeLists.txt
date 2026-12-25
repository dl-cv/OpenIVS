cmake_minimum_required(VERSION 3.16)

project(OpenIVS LANGUAGES CXX)

set(CMAKE_CXX_STANDARD 17)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
set(CMAKE_CXX_EXTENSIONS OFF)

if(NOT CMAKE_BUILD_TYPE AND NOT CMAKE_CONFIGURATION_TYPES)
    set(CMAKE_BUILD_TYPE Release CACHE STRING "构建类型（Debug/Release）" FORCE)
endif()

option(OPENIVS_BUILD_QT_DEMOS "构建 C++ Qt 示例程序" ON)
option(OPENIVS_BUILD_QT_DEMO4 "构建 C++ 测试程序 4（dlcv_infer_cpp_qt_demo4）" ON)
option(OPENIVS_BUILD_QT_DEMO "构建 C++ 测试程序（dlcv_infer_cpp_qt_demo）" ON)

set(DLCV_ROOT "$ENV{DLCV_ROOT}" CACHE PATH "DLCV 运行时根目录（例如 /root/dlcv 或 /usr/local/dlcv）")
set(DLCVPRO_INFER_INCLUDE "$ENV{DLCVPRO_INFER_INCLUDE}" CACHE PATH "dlcvpro_infer 头文件目录（包含 json/json.hpp）")

if(NOT DLCV_ROOT)
    foreach(_candidate "/root/dlcv" "/usr/local/dlcv")
        if(EXISTS "${_candidate}")
            set(DLCV_ROOT "${_candidate}" CACHE PATH "DLCV 运行时根目录" FORCE)
            break()
        endif()
    endforeach()
endif()

if(NOT DLCVPRO_INFER_INCLUDE)
    set(_json_include_candidates
        "${CMAKE_CURRENT_SOURCE_DIR}/third_party/dlcvpro_infer/include"
    )
    if(DLCV_ROOT)
        file(GLOB _dlcv_site_includes
            "${DLCV_ROOT}/lib/python*/site-packages/dlcvpro_infer/include"
        )
        list(APPEND _json_include_candidates ${_dlcv_site_includes})
        list(APPEND _json_include_candidates "${DLCV_ROOT}/include")
    endif()
    list(APPEND _json_include_candidates "/usr/include")

    foreach(_inc ${_json_include_candidates})
        if(EXISTS "${_inc}/json/json.hpp" OR EXISTS "${_inc}/nlohmann/json.hpp")
            set(DLCVPRO_INFER_INCLUDE "${_inc}" CACHE PATH "dlcvpro_infer 或 nlohmann/json 头文件目录" FORCE)
            break()
        endif()
    endforeach()
endif()

find_package(Threads REQUIRED)
find_package(OpenCV REQUIRED COMPONENTS core imgproc imgcodecs)

message(STATUS "OpenIVS OpenCV version: ${OpenCV_VERSION}")
message(STATUS "OpenIVS OpenCV include: ${OpenCV_INCLUDE_DIRS}")
set(_openivs_extra_include_dirs)
if(DLCVPRO_INFER_INCLUDE)
    message(STATUS "OpenIVS JSON include:   ${DLCVPRO_INFER_INCLUDE}")
    list(APPEND _openivs_extra_include_dirs "${DLCVPRO_INFER_INCLUDE}")
    if(NOT EXISTS "${DLCVPRO_INFER_INCLUDE}/json/json.hpp" AND EXISTS "${DLCVPRO_INFER_INCLUDE}/nlohmann/json.hpp")
        set(_openivs_json_shim_dir "${CMAKE_BINARY_DIR}/generated_include")
        file(MAKE_DIRECTORY "${_openivs_json_shim_dir}/json")
        file(WRITE "${_openivs_json_shim_dir}/json/json.hpp" "#pragma once\n#include <nlohmann/json.hpp>\n")
        list(APPEND _openivs_extra_include_dirs "${_openivs_json_shim_dir}")
    endif()
endif()

set(CMAKE_RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/bin")
set(CMAKE_LIBRARY_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/bin")
set(CMAKE_ARCHIVE_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/lib")

set(DLCV_INFER_CPP_SOURCES
    dlcv_infer_cpp/dlcv_infer.cpp
    dlcv_infer_cpp/dlcv_infer_c_api.cpp
    dlcv_infer_cpp/dlcv_sntl_admin.cpp
    dlcv_infer_cpp/flow/GraphExecutor.cpp
    dlcv_infer_cpp/flow/FlowIndex.cpp
    dlcv_infer_cpp/flow/FlowGraphModel.cpp
    dlcv_infer_cpp/flow/modules/ModelModules.cpp
    dlcv_infer_cpp/flow/modules/CurveTextAffineModule.cpp
    dlcv_infer_cpp/flow/modules/InputModules.cpp
    dlcv_infer_cpp/flow/modules/OutputModules.cpp
    dlcv_infer_cpp/flow/modules/SlidingModules.cpp
    dlcv_infer_cpp/flow/modules/ImageGenerationModule.cpp
    dlcv_infer_cpp/flow/modules/ImageRotateByClsModule.cpp
    dlcv_infer_cpp/flow/modules/BBoxIoUDedupModule.cpp
    dlcv_infer_cpp/flow/modules/PolyFilterModule.cpp
    dlcv_infer_cpp/flow/modules/PadPostProcessModule.cpp
    dlcv_infer_cpp/flow/modules/ContourSmoothModule.cpp
    dlcv_infer_cpp/flow/modules/RingWidthStdModule.cpp
    dlcv_infer_cpp/flow/modules/ResultFilterRegionModule.cpp
    dlcv_infer_cpp/flow/modules/StrokeToPointsModule.cpp
    dlcv_infer_cpp/flow/modules/VisualizeModules.cpp
    dlcv_infer_cpp/flow/modules/TemplateModules.cpp
    dlcv_infer_cpp/flow/modules/ImageTransformModules.cpp
    dlcv_infer_cpp/flow/modules/ResultFilterModules.cpp
    dlcv_infer_cpp/flow/modules/MergeModules.cpp
    dlcv_infer_cpp/flow/modules/BoxModules.cpp
    dlcv_infer_cpp/flow/modules/CheckModules.cpp
    dlcv_infer_cpp/flow/modules/ForegroundBackgroundStatisticsModule.cpp
    dlcv_infer_cpp/flow/modules/AlgorithmModules.cpp
    dlcv_infer_cpp/flow/modules/BlobAnalysisModule.cpp
    dlcv_infer_cpp/flow/modules/BarcodeReaderModule.cpp
    dlcv_infer_cpp/flow/modules/BarcodeEnhancer.cpp
    dlcv_infer_cpp/flow/modules/dpm/DpmEnhancer.cpp
)

add_library(dlcv_infer_cpp SHARED ${DLCV_INFER_CPP_SOURCES})

target_compile_definitions(dlcv_infer_cpp
    PRIVATE
        DLCV_INFER_CPP_EXPORTS
)

target_include_directories(dlcv_infer_cpp
    PUBLIC
        "${CMAKE_CURRENT_SOURCE_DIR}/dlcv_infer_cpp"
        ${OpenCV_INCLUDE_DIRS}
)
if(_openivs_extra_include_dirs)
    target_include_directories(dlcv_infer_cpp PUBLIC ${_openivs_extra_include_dirs})
endif()

target_link_libraries(dlcv_infer_cpp
    PUBLIC
        opencv_core
        opencv_imgproc
        opencv_imgcodecs
    PRIVATE
        ${CMAKE_DL_LIBS}
        Threads::Threads
)

if(CMAKE_CXX_COMPILER_ID MATCHES "GNU|Clang")
    set_source_files_properties(
        dlcv_infer_cpp/flow/modules/BarcodeEnhancer.cpp
        dlcv_infer_cpp/flow/modules/dpm/DpmEnhancer.cpp
        PROPERTIES COMPILE_OPTIONS "-ffp-contract=off"
    )
endif()

set_target_properties(dlcv_infer_cpp PROPERTIES
    POSITION_INDEPENDENT_CODE ON
    BUILD_RPATH "\$ORIGIN"
)

if(OPENIVS_BUILD_QT_DEMOS)
    find_package(QT NAMES Qt6 Qt5 REQUIRED COMPONENTS Widgets)
    find_package(Qt${QT_VERSION_MAJOR} REQUIRED COMPONENTS Widgets)
    message(STATUS "OpenIVS Qt version:     ${Qt${QT_VERSION_MAJOR}_VERSION} (Qt${QT_VERSION_MAJOR})")

    if(OPENIVS_BUILD_QT_DEMO4)
        add_executable(dlcv_infer_cpp_qt_demo4
            dlcv_infer_cpp_qt_demo4/main.cpp
            dlcv_infer_cpp_qt_demo4/MainWindow.cpp
            dlcv_infer_cpp_qt_demo2/CudaMemoryInfo.cpp
            dlcv_infer_cpp_qt_demo/ImageViewerWidget.cpp
        )
        target_include_directories(dlcv_infer_cpp_qt_demo4
            PRIVATE
                "${CMAKE_CURRENT_SOURCE_DIR}/dlcv_infer_cpp_qt_demo4"
                "${CMAKE_CURRENT_SOURCE_DIR}/dlcv_infer_cpp_qt_demo2"
                "${CMAKE_CURRENT_SOURCE_DIR}/dlcv_infer_cpp_qt_demo"
        )
        target_link_libraries(dlcv_infer_cpp_qt_demo4
            PRIVATE
                dlcv_infer_cpp
                Qt${QT_VERSION_MAJOR}::Widgets
                ${CMAKE_DL_LIBS}
                Threads::Threads
        )
        set_target_properties(dlcv_infer_cpp_qt_demo4 PROPERTIES
            BUILD_RPATH "\$ORIGIN"
            INSTALL_RPATH "\$ORIGIN"
        )
    endif()

    if(OPENIVS_BUILD_QT_DEMO)
        add_executable(dlcv_infer_cpp_qt_demo
            dlcv_infer_cpp_qt_demo/main.cpp
            dlcv_infer_cpp_qt_demo/MainWindow.cpp
            dlcv_infer_cpp_qt_demo/ImageViewerWidget.cpp
        )
        target_include_directories(dlcv_infer_cpp_qt_demo
            PRIVATE
                "${CMAKE_CURRENT_SOURCE_DIR}/dlcv_infer_cpp_qt_demo"
        )
        target_link_libraries(dlcv_infer_cpp_qt_demo
            PRIVATE
                dlcv_infer_cpp
                Qt${QT_VERSION_MAJOR}::Widgets
                ${CMAKE_DL_LIBS}
                Threads::Threads
        )
        set_target_properties(dlcv_infer_cpp_qt_demo PROPERTIES
            BUILD_RPATH "\$ORIGIN"
            INSTALL_RPATH "\$ORIGIN"
        )
    endif()
endif()
