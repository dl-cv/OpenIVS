#pragma once

#include <atomic>
#include <chrono>
#include <cmath>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <fstream>
#include <limits>
#include <memory>
#include <stdexcept>
#include <string>
#include <system_error>
#include <unordered_set>
#include <vector>

#ifdef _WIN32
#ifndef NOMINMAX
#define NOMINMAX
#endif
#include <Windows.h>
#endif

#include "opencv2/imgproc.hpp"

#include "flow/BaseModule.h"
#include "flow/FlowGraphModel.h"
#include "flow/FlowPayloadTypes.h"
#include "flow/GraphExecutor.h"
#include "flow/ModuleRegistry.h"
#include "flow/modules/ModelModules.h"
#include "flow/utils/MaskRleUtils.h"

namespace dlcv_flow_perf_test {

using dlcv_infer::flow::BaseModule;
using dlcv_infer::flow::CalculateMaskArea;
using dlcv_infer::flow::CompiledChannelBinding;
using dlcv_infer::flow::CompiledNodePlan;
using dlcv_infer::flow::ExecutionContext;
using dlcv_infer::flow::FlowBatchResult;
using dlcv_infer::flow::FlowFrontendByNodePayload;
using dlcv_infer::flow::FlowGraphModel;
using dlcv_infer::flow::FlowResultDedupIndex;
using dlcv_infer::flow::FlowResultItem;
using dlcv_infer::flow::Json;
using dlcv_infer::flow::MaskInfoToIdentity;
using dlcv_infer::flow::MaskInfoToMat;
using dlcv_infer::flow::MatToMaskIdentity;
using dlcv_infer::flow::MatToMaskInfo;
using dlcv_infer::flow::ModuleImage;
using dlcv_infer::flow::ModuleIO;
using dlcv_infer::flow::ModuleRegistry;
using dlcv_infer::flow::TransformationState;
using dlcv_infer::flow::TryComputeMinAreaRectFromMaskInfo;

inline std::uint64_t DoubleBits(double v) {
    std::uint64_t bits = 0;
    std::memcpy(&bits, &v, sizeof(bits));
    return bits;
}

inline int RunFlowPerfRegressionSelfTest() {
    int checks = 0;
    auto check = [&](bool cond, const std::string& msg) {
        if (!cond) {
            throw std::runtime_error("flow-perf-regression-selftest failed: " + msg);
        }
        ++checks;
    };

    try {
        // 1. H1 + F4 + L1 + 六.3: 下游掩膜策略、RunCompiled 运行时属性往返切换与 _mask_identity 跳过
        {
            auto filterFactory = ModuleRegistry::Get("post_process/result_filter_advanced");
            check(static_cast<bool>(filterFactory), "result_filter_advanced registered");

            std::vector<CompiledNodePlan> plan(3);
            plan[0].NodeIndex = 0;
            plan[0].NodeId = 1;
            plan[0].Type = "model/instance_seg";

            plan[1].NodeIndex = 1;
            plan[1].NodeId = 2;
            plan[1].Type = "post_process/result_filter_advanced";
            plan[1].BaseProperties = Json::object({{"enable_mask_area", false}});
            CompiledChannelBinding b01;
            b01.ChannelKind = 1; // result_chan
            b01.SrcNodeIdx = 0;
            plan[1].ChannelInputs.push_back(b01);

            plan[2].NodeIndex = 2;
            plan[2].NodeId = 3;
            plan[2].Type = "output/return_json";
            CompiledChannelBinding b12;
            b12.ChannelKind = 1; // result_chan
            b12.SrcNodeIdx = 1;
            plan[2].ChannelInputs.push_back(b12);

            std::vector<uint8_t> reqAlways;
            std::vector<uint8_t> reachesOut;
            dlcv_infer::flow::detail::ComputeDownstreamMaskRequirements(plan, nullptr, reqAlways, reachesOut);
            check(reqAlways[0] == 0 && reachesOut[0] == 1,
                  "H1 compile-time enable_mask_area=false -> needsAlways=false, reachesOut=true");

            // 保守回退：未知/不可解析布尔属性按需要掩膜处理
            std::vector<CompiledNodePlan> ambPlan(2);
            ambPlan[0].Type = "model/instance_seg";
            ambPlan[1].Type = "features/image_generation";
            ambPlan[1].BaseProperties = Json::object({{"mask_mode", "ambiguous"}});
            ambPlan[1].ChannelInputs.push_back(b01);
            dlcv_infer::flow::detail::ComputeDownstreamMaskRequirements(ambPlan, nullptr, reqAlways, reachesOut);
            check(reqAlways[0] == 1, "H1 ambiguous mask_mode falls back conservatively to true");

            // L1: 无 result_chan 消费者时 reachesOut=false，且仅通过 image_chan 连接不传播需求
            std::vector<CompiledNodePlan> danglingPlan(2);
            danglingPlan[0].Type = "model/det";
            danglingPlan[1].Type = "output/return_json";
            CompiledChannelBinding imgOnly;
            imgOnly.ChannelKind = 0; // image_chan
            imgOnly.SrcNodeIdx = 0;
            danglingPlan[1].ChannelInputs.push_back(imgOnly);
            dlcv_infer::flow::detail::ComputeDownstreamMaskRequirements(danglingPlan, nullptr, reqAlways, reachesOut);
            check(reqAlways[0] == 0 && reachesOut[0] == 0,
                  "L1 image-only binding does not propagate mask demand");

            // 六.3 + H1 策略函数检查
            ExecutionContext ctx;
            ctx.Set<Json>("infer_params", Json::object({{"with_mask", false}}));
            check(!dlcv_infer::flow::detail::ShouldPreserveMaskInFlowPolicy(true, false, true, &ctx),
                  "with_mask=false + needsAlways=false skips mask");
            check(dlcv_infer::flow::detail::ShouldPreserveMaskInFlowPolicy(true, true, true, &ctx),
                  "H1 runtime needsAlways=true overrides with_mask=false");
            check(!dlcv_infer::flow::detail::ShouldPreserveMaskInFlowPolicy(true, false, false, &ctx),
                  "unreachable output skips mask");

            // 1a. 会话级 RefreshSessionPropertiesAndMaskPolicy 连续切换与 F4 异常回滚测试
            {
                auto modelFactory = ModuleRegistry::Get("model/instance_seg");
                dlcv_infer::flow::CompiledGraphPlan policyPlan;
                policyPlan.Nodes.resize(3);
                policyPlan.Nodes[0].NodeIndex = 0;
                policyPlan.Nodes[0].NodeId = 1;
                policyPlan.Nodes[0].Type = "model/instance_seg";

                policyPlan.Nodes[1].NodeIndex = 1;
                policyPlan.Nodes[1].NodeId = 2;
                policyPlan.Nodes[1].Type = "post_process/result_filter_advanced";
                policyPlan.Nodes[1].RawProperties = Json::object({{"enable_mask_area", false}});
                policyPlan.Nodes[1].BaseProperties = policyPlan.Nodes[1].RawProperties;
                policyPlan.Nodes[1].ChannelInputs.push_back(b01);

                policyPlan.Nodes[2].NodeIndex = 2;
                policyPlan.Nodes[2].NodeId = 3;
                policyPlan.Nodes[2].Type = "output/return_json";
                policyPlan.Nodes[2].ChannelInputs.push_back(b12);

                dlcv_infer::flow::GraphExecutionSession session;
                session.Modules.resize(3);
                session.Modules[1] = filterFactory(2, "", policyPlan.Nodes[1].BaseProperties, nullptr);

                ExecutionContext sessCtx;
                const Json wmFalse = Json::object({{"with_mask", false}});
                const Json wmFalseAreaTrue = Json::object({{"with_mask", false}, {"enable_mask_area", true}});
                const Json wmFalseAreaFalse = Json::object({{"with_mask", false}, {"enable_mask_area", false}});

                auto evalSessionPolicy = [&]() {
                    const bool needsAlways = session.HasSessionMaskPolicy
                        ? (session.SessionDownstreamNeedsMaskAlways[0] != 0)
                        : policyPlan.Nodes[0].DownstreamNeedsMaskAlways;
                    const bool reachesOut = session.HasSessionMaskPolicy
                        ? (session.SessionDownstreamReachesOutput[0] != 0)
                        : policyPlan.Nodes[0].DownstreamReachesOutput;
                    return dlcv_infer::flow::detail::ShouldPreserveMaskInFlowPolicy(
                        true, needsAlways, reachesOut, &sessCtx);
                };

                dlcv_infer::flow::detail::ComputeDownstreamMaskRequirements(
                    policyPlan.Nodes, nullptr, reqAlways, reachesOut);
                policyPlan.Nodes[0].DownstreamNeedsMaskAlways = (reqAlways[0] != 0);
                policyPlan.Nodes[0].DownstreamReachesOutput = (reachesOut[0] != 0);

                // 请求 1：默认参数（enable_mask_area=false）
                sessCtx.Set<Json>("infer_params", wmFalse);
                dlcv_infer::flow::detail::RefreshSessionPropertiesAndMaskPolicy(policyPlan, session, &wmFalse);
                check(!session.HasSessionMaskPolicy && !evalSessionPolicy(),
                      "H1 session default enable_mask_area=false skips mask");

                // 请求 2：运行时开启 enable_mask_area=true
                sessCtx.Set<Json>("infer_params", wmFalseAreaTrue);
                dlcv_infer::flow::detail::RefreshSessionPropertiesAndMaskPolicy(policyPlan, session, &wmFalseAreaTrue);
                check(session.HasSessionMaskPolicy &&
                      session.SessionDownstreamNeedsMaskAlways[0] == 1 &&
                      session.Modules[1]->Properties.at("enable_mask_area").get<bool>() &&
                      !policyPlan.Nodes[0].DownstreamNeedsMaskAlways &&
                      evalSessionPolicy(),
                      "H1 session runtime override enable_mask_area=true forces mask preservation");

                // 请求 3：显式关闭 enable_mask_area=false
                sessCtx.Set<Json>("infer_params", wmFalseAreaFalse);
                dlcv_infer::flow::detail::RefreshSessionPropertiesAndMaskPolicy(policyPlan, session, &wmFalseAreaFalse);
                check(session.HasSessionMaskPolicy &&
                      session.SessionDownstreamNeedsMaskAlways[0] == 0 &&
                      !session.Modules[1]->Properties.at("enable_mask_area").get<bool>() &&
                      !evalSessionPolicy(),
                      "H1 session explicit enable_mask_area=false restores skip");

                // 请求 4：恢复默认（无覆盖参数）
                sessCtx.Set<Json>("infer_params", wmFalse);
                dlcv_infer::flow::detail::RefreshSessionPropertiesAndMaskPolicy(policyPlan, session, &wmFalse);
                check(!session.HasSessionMaskPolicy && !evalSessionPolicy(),
                      "H1 session restored default clears custom session policy");

                // F4：模拟 OnPropertiesUpdated 抛出异常，验证空模块跳过下的准确回滚与 Dirty 恢复
                class ThrowingPropsModule final : public BaseModule {
                public:
                    bool ShouldThrow = true;
                    bool UpdatedCacheEnabled = false;
                    using BaseModule::BaseModule;
                    void OnPropertiesUpdated() override {
                        UpdatedCacheEnabled = Properties.value("enable_mask_area", false);
                        if (ShouldThrow && UpdatedCacheEnabled) {
                            throw std::runtime_error("injected_props_error");
                        }
                    }
                    ModuleIO Process(const std::vector<ModuleImage>& images, const Json& results) override {
                        return ModuleIO(images, results, Json::array());
                    }
                };
                auto throwingMod = std::make_unique<ThrowingPropsModule>(
                    3, "", Json::object({{"enable_mask_area", false}}), nullptr);
                ThrowingPropsModule* throwingRaw = throwingMod.get();
                session.Modules[2] = std::move(throwingMod);

                bool threwProps = false;
                try {
                    dlcv_infer::flow::detail::RefreshSessionPropertiesAndMaskPolicy(
                        policyPlan, session, &wmFalseAreaTrue);
                } catch (const std::runtime_error&) {
                    threwProps = true;
                }
                check(threwProps && session.PropertiesDirty &&
                      !session.HasSessionMaskPolicy &&
                      session.LastInferParams.empty() &&
                      !session.Modules[1]->Properties.at("enable_mask_area").get<bool>() &&
                      !throwingRaw->Properties.at("enable_mask_area").get<bool>() &&
                      !throwingRaw->UpdatedCacheEnabled,
                      "F4 OnPropertiesUpdated throw rolls back both prior and throwing module properties and cache");

                throwingRaw->ShouldThrow = false;
                dlcv_infer::flow::detail::RefreshSessionPropertiesAndMaskPolicy(
                    policyPlan, session, &wmFalseAreaTrue);
                check(!session.PropertiesDirty && session.HasSessionMaskPolicy &&
                      session.SessionDownstreamNeedsMaskAlways[0] == 1 &&
                      evalSessionPolicy(),
                      "F4 session recovers cleanly on next refresh after exception");
            }

            // 1b. 真实 FlowGraphModel + GraphExecutor::RunCompiled 使用独立临时文件连续执行属性切换
            const Json flow = Json::object({
                {"nodes", Json::array({
                    Json::object({
                        {"id", 1}, {"order", 1}, {"type", "input/frontend_image"},
                        {"outputs", Json::array({
                            Json::object({{"type", "image_chan"}, {"links", Json::array({10})}}),
                            Json::object({{"type", "result_chan"}, {"links", Json::array({11})}})
                        })}
                    }),
                    Json::object({
                        {"id", 2}, {"order", 2}, {"type", "input/build_results"},
                        {"properties", Json::object({
                            {"category_name", "item"},
                            {"score", 0.9},
                            {"bbox_x", 10.0}, {"bbox_y", 10.0}, {"bbox_w", 6.0}, {"bbox_h", 6.0}
                        })},
                        {"inputs", Json::array({
                            Json::object({{"type", "image_chan"}, {"link", 10}}),
                            Json::object({{"type", "result_chan"}, {"link", 11}})
                        })},
                        {"outputs", Json::array({
                            Json::object({{"type", "image_chan"}, {"links", Json::array({20})}}),
                            Json::object({{"type", "result_chan"}, {"links", Json::array({21})}})
                        })}
                    }),
                    Json::object({
                        {"id", 3}, {"order", 3}, {"type", "post_process/result_filter_advanced"},
                        {"properties", Json::object({
                            {"enable_bbox_area", false},
                            {"bbox_area_min", 100.0},
                            {"bbox_area_max", 500.0}
                        })},
                        {"inputs", Json::array({
                            Json::object({{"type", "image_chan"}, {"link", 20}}),
                            Json::object({{"type", "result_chan"}, {"link", 21}})
                        })},
                        {"outputs", Json::array({
                            Json::object({{"type", "image_chan"}, {"links", Json::array({30})}}),
                            Json::object({{"type", "result_chan"}, {"links", Json::array({31})}})
                        })}
                    }),
                    Json::object({
                        {"id", 4}, {"order", 4}, {"type", "output/return_json"},
                        {"inputs", Json::array({
                            Json::object({{"type", "image_chan"}, {"link", 30}}),
                            Json::object({{"type", "result_chan"}, {"link", 31}})
                        })},
                        {"outputs", Json::array()}
                    })
                })}
            });

            static std::atomic<std::uint64_t> s_tempSeq{0};
            const auto tick = std::chrono::steady_clock::now().time_since_epoch().count();
            std::string tempPath;
            const std::string flowText = flow.dump(2);
            struct TempCleanup {
                std::string Path;
                ~TempCleanup() {
                    if (!Path.empty()) {
                        std::remove(Path.c_str());
                    }
                }
            };
#ifdef _WIN32
            char tmpDirBuf[MAX_PATH] = {0};
            const DWORD tmpDirLen = GetTempPathA(MAX_PATH, tmpDirBuf);
            check(tmpDirLen > 0 && tmpDirLen < MAX_PATH, "GetTempPathA succeeded");
            HANDLE hFile = INVALID_HANDLE_VALUE;
            for (int attempt = 0; attempt < 16; ++attempt) {
                const std::uint64_t seq = ++s_tempSeq;
                tempPath = std::string(tmpDirBuf, tmpDirLen) + "openivs_perf_reg_" +
                    std::to_string(GetCurrentProcessId()) + "_" +
                    std::to_string(tick) + "_" + std::to_string(seq) + ".json";
                hFile = CreateFileA(
                    tempPath.c_str(),
                    GENERIC_WRITE,
                    0,
                    nullptr,
                    CREATE_NEW,
                    FILE_ATTRIBUTE_NORMAL,
                    nullptr);
                if (hFile != INVALID_HANDLE_VALUE) break;
                check(GetLastError() == ERROR_FILE_EXISTS, "CreateFileA exclusive create failed");
            }
            check(hFile != INVALID_HANDLE_VALUE, "CreateFileA exclusive temp file acquired");
            TempCleanup cleanup{tempPath};
            DWORD bytesWritten = 0;
            const BOOL wroteOk = WriteFile(
                hFile,
                flowText.data(),
                static_cast<DWORD>(flowText.size()),
                &bytesWritten,
                nullptr);
            CloseHandle(hFile);
            check(wroteOk && bytesWritten == static_cast<DWORD>(flowText.size()),
                  "WriteFile wrote full temp flow json");
#else
            const std::uint64_t seq = ++s_tempSeq;
            tempPath = "/tmp/openivs_perf_reg_" +
                std::to_string(tick) + "_" + std::to_string(seq) + ".json";
            TempCleanup cleanup{tempPath};
            {
                std::ofstream ofs(tempPath, std::ios::binary);
                check(static_cast<bool>(ofs), "write unique temp flow json for RunCompiled test");
                ofs << flowText;
            }
#endif

            FlowGraphModel fg;
            const Json loadReport = fg.Load(tempPath, 0);
            check(loadReport.is_object() && loadReport.value("code", 1) == 0, "H1 FlowGraphModel Load");

            cv::Mat img64(64, 64, CV_8UC3, cv::Scalar(0, 0, 0));
            const Json outDefault1 = fg.InferOneOutJson(img64, Json::object({{"with_mask", false}}));
            const Json outEnabled = fg.InferOneOutJson(img64, Json::object({
                {"with_mask", false},
                {"enable_bbox_area", true}
            }));
            const Json outDisabled = fg.InferOneOutJson(img64, Json::object({
                {"with_mask", false},
                {"enable_bbox_area", false}
            }));
            const Json outRestored = fg.InferOneOutJson(img64, Json::object({{"with_mask", false}}));

            check(outDefault1.is_array() && outDefault1.size() == 1,
                  "H1 RunCompiled default enable_bbox_area=false keeps item");
            check(outEnabled.is_array() && outEnabled.empty(),
                  "H1 RunCompiled runtime override enable_bbox_area=true filters 6x6 item");
            check(outDisabled.is_array() && outDisabled.size() == 1,
                  "H1 RunCompiled explicit enable_bbox_area=false keeps item");
            check(outRestored.is_array() && outRestored.size() == 1,
                  "H1 RunCompiled restored default enable_bbox_area=false keeps item");
        }

        // 2. F1: rbox_correction 清除 _mask_identity，增减掩膜旁支时主分支输出条数与内容完全一致
        {
            auto rboxCorrFactory = ModuleRegistry::Get("post_process/rbox_correction");
            auto returnFactory = ModuleRegistry::Get("output/return_json");
            check(static_cast<bool>(rboxCorrFactory) && static_cast<bool>(returnFactory),
                  "F1 rbox_correction and return_json registered");

            cv::Mat mA(20, 20, CV_8UC1, cv::Scalar(0));
            mA(cv::Rect(0, 0, 10, 4)).setTo(cv::Scalar(255));
            cv::Mat mB(20, 20, CV_8UC1, cv::Scalar(0));
            mB(cv::Rect(10, 16, 10, 4)).setTo(cv::Scalar(255));
            const std::string idA = MatToMaskIdentity(mA);
            const std::string idB = MatToMaskIdentity(mB);
            const Json rleA = MatToMaskInfo(mA);
            const Json rleB = MatToMaskInfo(mB);

            cv::Mat img(80, 80, CV_8UC3, cv::Scalar(0, 0, 0));
            const std::vector<double> rot2x3{0.0, 1.0, 0.0, -1.0, 0.0, 80.0};
            const TransformationState rotSt = TransformationState(80, 80).DeriveChild(rot2x3, 80, 80);
            ModuleImage wrap(img, img, rotSt, 0, "img-f1");
            std::vector<ModuleImage> images{wrap};

            const Json baseDet = Json::object({
                {"category_id", 2},
                {"category_name", "pad"},
                {"score", 0.95},
                {"area", 40.0},
                {"bbox", Json::array({20.0, 20.0, 20.0, 20.0, 0.0})},
                {"with_bbox", true},
                {"with_angle", true},
                {"angle", 0.0}
            });

            // 场景 1：无掩膜旁支 -> 模型产生不同 _mask_identity
            Json detNoSide1 = baseDet;
            detNoSide1["with_mask"] = false;
            detNoSide1["_mask_identity"] = idA;
            Json detNoSide2 = baseDet;
            detNoSide2["with_mask"] = false;
            detNoSide2["_mask_identity"] = idB;

            // 场景 2：存在掩膜旁支 -> 模型产生完整 mask_rle 与 mask_array
            Json detWithSide1 = baseDet;
            detWithSide1["with_mask"] = true;
            detWithSide1["mask_rle"] = rleA;
            detWithSide1["mask_array"] = Json::array({Json::array({255, 0}), Json::array({0, 0})});
            Json detWithSide2 = baseDet;
            detWithSide2["with_mask"] = true;
            detWithSide2["mask_rle"] = rleB;

            auto runRboxToOut = [&](const Json& d1, const Json& d2) -> Json {
                ExecutionContext ctx;
                ctx.Set<Json>("infer_params", Json::object({{"with_mask", false}}));
                auto corr = rboxCorrFactory(10, "", Json::object(), &ctx);
                auto ret = returnFactory(11, "", Json::object(), &ctx);
                const Json inArr = Json::array({Json::object({
                    {"type", "local"},
                    {"index", 0},
                    {"origin_index", 0},
                    {"image_id", wrap.ImageId},
                    {"transform", rotSt.ToJson()},
                    {"sample_results", Json::array({d1, d2})}
                })});
                const ModuleIO corrIo = corr->Process(images, inArr);
                check(corrIo.ResultList.size() == 1 && corrIo.ResultList[0].at("sample_results").size() == 2,
                      "F1 rbox_correction emitted 2 sample_results");
                for (const auto& sr : corrIo.ResultList[0].at("sample_results")) {
                    check(!sr.contains("_mask_identity") && !sr.contains("mask_rle") &&
                          !sr.contains("mask_array") && !sr.value("with_mask", true),
                          "F1 rbox_correction erased mask_rle/_mask_identity/mask_array and reset with_mask");
                }
                ret->Process(corrIo.ImageList, corrIo.ResultList);
                auto* typed = ctx.GetMutablePtr<std::vector<FlowFrontendByNodePayload>>("frontend_payloads_by_node");
                check(typed != nullptr && typed->size() == 1 && typed->at(0).Payload.ByImage.size() == 1,
                      "F1 typed payload non-null and non-empty");
                FlowResultDedupIndex dedup;
                std::vector<FlowResultItem> deduped;
                for (auto& r : typed->at(0).Payload.ByImage[0].Results) {
                    dedup.TryAppendUnique(deduped, std::move(r));
                }
                FlowBatchResult batch;
                batch.PerImageResults.push_back(std::move(deduped));
                return std::move(batch).ToFlowRootJson();
            };

            const Json rootNoSide = runRboxToOut(detNoSide1, detNoSide2);
            const Json rootWithSide = runRboxToOut(detWithSide1, detWithSide2);
            check(rootNoSide.at("result_list").size() == 1 &&
                  rootNoSide == rootWithSide,
                  "F1 rbox_correction + return_json keeps identical result count and content regardless of mask side-branch");

            // PolyFilter 删除掩膜时同步清理 _mask_identity
            auto polyFilterFactory = ModuleRegistry::Get("post_process/poly_filter");
            check(static_cast<bool>(polyFilterFactory), "F1 poly_filter registered");
            auto pfMod = polyFilterFactory(12, "", Json::object({{"fit_line", false}}), nullptr);
            Json pfDet = Json::object({
                {"category_id", 1},
                {"category_name", "pf"},
                {"score", 0.9},
                {"bbox", Json::array({0.0, 0.0, 20.0, 20.0})},
                {"with_mask", true},
                {"mask_rle", rleA},
                {"_mask_identity", idA}
            });
            const ModuleIO pfOut = pfMod->Process(images, Json::array({Json::object({
                {"type", "local"},
                {"index", 0},
                {"origin_index", 0},
                {"image_id", wrap.ImageId},
                {"transform", nullptr},
                {"sample_results", Json::array({pfDet})}
            })}));
            check(pfOut.ResultList.size() == 1 && pfOut.ResultList[0].at("sample_results").size() == 1,
                  "F1 poly_filter emitted 1 item");
            const Json& pfRes = pfOut.ResultList[0].at("sample_results")[0];
            check(!pfRes.contains("mask_rle") && !pfRes.contains("_mask_identity") &&
                  !pfRes.value("with_mask", true),
                  "F1 poly_filter erases mask_rle and _mask_identity cleanly");
        }

        // 3. F2 + H2: OutputModules / SlidingMerge / rbox_correction 的 bbox、polygon 与 polyline 坐标一致性
        {
            auto returnFactory = ModuleRegistry::Get("output/return_json");
            auto slidingMergeFactory = ModuleRegistry::Get("post_process/sliding_merge");
            auto rboxCorrFactory = ModuleRegistry::Get("post_process/rbox_correction");
            check(static_cast<bool>(returnFactory) && static_cast<bool>(slidingMergeFactory) &&
                  static_cast<bool>(rboxCorrFactory),
                  "F2 modules registered");

            cv::Mat img(200, 200, CV_8UC3, cv::Scalar(0, 0, 0));
            std::vector<ModuleImage> images{
                ModuleImage(img, img, TransformationState(200, 200), 0, "img-0")
            };

            const Json polyDet = Json::object({
                {"category_id", 1},
                {"category_name", "poly_obj"},
                {"score", 0.92},
                {"bbox", Json::array({10.0, 20.0, 20.0, 20.0})},
                {"with_bbox", true},
                {"with_angle", false},
                {"with_mask", false},
                {"polygon", Json::array({
                    Json::array({10.0, 20.0}),
                    Json::array({30.0, 20.0}),
                    Json::array({30.0, 40.0})
                })},
                {"extra_info", Json::object({
                    {"polyline", Json::array({
                        Json::array({10.0, 20.0}),
                        Json::array({30.0, 40.0})
                    })}
                })}
            });
            const Json cropTransform = Json::object({
                {"crop_box", Json::array({50, 100, 80, 80})},
                {"original_size", Json::array({200, 200})},
                {"output_size", Json::array({80, 80})},
                {"affine_2x3", Json::array({1.0, 0.0, -50.0, 0.0, 1.0, -100.0})}
            });
            const Json alignedEntry = Json::object({
                {"type", "local"},
                {"index", 0},
                {"origin_index", 0},
                {"transform", nullptr},
                {"sample_results", Json::array({polyDet})}
            });
            const Json matchedEntry = Json::object({
                {"type", "local"},
                {"index", 0},
                {"origin_index", 0},
                {"transform", cropTransform},
                {"sample_results", Json::array({polyDet})}
            });

            // 3a. 对齐路径：transform:null + with_mask=false
            {
                ExecutionContext ctx;
                ctx.Set<Json>("infer_params", Json::object({{"with_mask", false}}));
                auto mod = returnFactory(10, "", Json::object(), &ctx);
                mod->Process(images, Json::array({alignedEntry}));
                auto* typed = ctx.GetMutablePtr<std::vector<FlowFrontendByNodePayload>>("frontend_payloads_by_node");
                check(typed != nullptr && typed->size() == 1 &&
                      typed->at(0).Payload.ByImage.size() == 1 &&
                      typed->at(0).Payload.ByImage[0].Results.size() == 1,
                      "H2 aligned path emitted 1 item");
                const Json j = typed->at(0).Payload.ByImage[0].Results[0].ToJson();
                check(j.at("bbox") == Json::array({10, 20, 30, 40}),
                      "H2 aligned transform:null bbox matches");
                check(!j.contains("poly") && !j.contains("mask_rle") && !j.contains("_mask_identity"),
                      "H2 with_mask=false omits poly/mask_rle/_mask_identity");
            }

            // 3b. 非对齐路径 + extra_info.polyline 与 geometryTransform 一致（with_mask=false）
            {
                ExecutionContext ctx;
                ctx.Set<Json>("infer_params", Json::object({{"with_mask", false}}));
                auto mod = returnFactory(11, "", Json::object(), &ctx);
                mod->Process(images, Json::array({matchedEntry, Json::object({{"type", "other"}})}));
                auto* typed = ctx.GetMutablePtr<std::vector<FlowFrontendByNodePayload>>("frontend_payloads_by_node");
                check(typed != nullptr && typed->size() == 1 &&
                      typed->at(0).Payload.ByImage.size() == 1 &&
                      typed->at(0).Payload.ByImage[0].Results.size() == 1,
                      "H2 matched path emitted 1 item");
                const Json j = typed->at(0).Payload.ByImage[0].Results[0].ToJson();
                check(j.at("bbox") == Json::array({60, 120, 80, 140}),
                      "H2 matched path transforms bbox using entry polygon transform even when with_mask=false");
                check(j.at("extra_info").at("polyline")[0] == Json::array({60.0, 120.0}) &&
                      j.at("extra_info").at("polyline")[1] == Json::array({80.0, 140.0}),
                      "F2 ReturnJsonMapExtraInfo uses geometryTransform matching polygon");
                check(!j.contains("poly") && !j.contains("mask_rle"),
                      "H2 matched path omits poly when with_mask=false");
            }

            // 3c. SlidingMerge 非零滑窗偏移 (100, 50) 下同步变换 polygon / poly / extra_info.polyline
            {
                cv::Mat winMat = img(cv::Rect(100, 50, 80, 80)).clone();
                const std::vector<double> a2x3{1.0, 0.0, -100.0, 0.0, 1.0, -50.0};
                TransformationState st = TransformationState(200, 200).DeriveChild(a2x3, 80, 80);
                st.CropBox = {100, 50, 80, 80};
                ModuleImage winWrap(winMat, img, st, 0, "win-0");
                winWrap.SlidingMeta.Valid = true;
                winWrap.SlidingMeta.GridX = 0;
                winWrap.SlidingMeta.GridY = 0;
                winWrap.SlidingMeta.X = 100;
                winWrap.SlidingMeta.Y = 50;
                winWrap.SlidingMeta.W = 80;
                winWrap.SlidingMeta.H = 80;

                const Json singleRingPoly = Json::array({
                    Json::array({2.0, 3.0}),
                    Json::array({12.0, 3.0}),
                    Json::array({12.0, 13.0})
                });
                const Json multiRingPoly = Json::array({singleRingPoly});

                Json localPolySingle = Json::object({
                    {"category_id", 1},
                    {"category_name", "edge"},
                    {"score", 0.9},
                    {"bbox", Json::array({2.0, 3.0, 10.0, 10.0})},
                    {"with_bbox", true},
                    {"with_angle", false},
                    {"with_mask", false},
                    {"polygon", singleRingPoly},
                    {"poly", singleRingPoly},
                    {"extra_info", Json::object({
                        {"polyline", Json::array({
                            Json::array({2.0, 3.0}),
                            Json::array({12.0, 13.0})
                        })}
                    })}
                });
                Json localPolyMulti = localPolySingle;
                localPolyMulti["poly"] = multiRingPoly;

                const Json winIn = Json::array({Json::object({
                    {"type", "local"},
                    {"index", 0},
                    {"origin_index", 0},
                    {"image_id", winWrap.ImageId},
                    {"transform", st.ToJson()},
                    {"sample_results", Json::array({localPolySingle, localPolyMulti})}
                })});

                for (bool dedupFlag : {false, true}) {
                    auto smMod = slidingMergeFactory(12, "", Json::object({{"dedup_results", dedupFlag}}), nullptr);
                    const ModuleIO smOut = smMod->Process({winWrap}, winIn);
                    check(smOut.ResultList.size() == 1 &&
                          smOut.ResultList[0].at("transform").is_null() &&
                          smOut.ResultList[0].at("sample_results").size() == 2,
                          "F2-1 sliding_merge output entry present with null transform");

                    const Json& outSingle = smOut.ResultList[0].at("sample_results")[0];
                    check(outSingle.at("bbox") == Json::array({102, 53, 10, 10}),
                          "F2-1 sliding_merge global bbox mapped");
                    check(outSingle.at("polygon")[0] == Json::array({102.0, 53.0}) &&
                          outSingle.at("polygon")[2] == Json::array({112.0, 63.0}),
                          "F2-1 sliding_merge global polygon mapped");
                    check(outSingle.at("poly").is_array() && outSingle.at("poly").size() == 3 &&
                          outSingle.at("poly")[0] == Json::array({102.0, 53.0}) &&
                          outSingle.at("poly")[2] == Json::array({112.0, 63.0}),
                          "F2-1 sliding_merge single-ring poly preserves shape and maps coords");
                    check(outSingle.at("extra_info").at("polyline")[0] == Json::array({102.0, 53.0}) &&
                          outSingle.at("extra_info").at("polyline")[1] == Json::array({112.0, 63.0}),
                          "F2-1 sliding_merge global polyline mapped");

                    const Json& outMulti = smOut.ResultList[0].at("sample_results")[1];
                    check(outMulti.at("poly").is_array() && outMulti.at("poly").size() == 1 &&
                          outMulti.at("poly")[0].is_array() && outMulti.at("poly")[0].size() == 3 &&
                          outMulti.at("poly")[0][0] == Json::array({102.0, 53.0}),
                          "F2-1 sliding_merge multi-ring poly preserves shape and maps coords");
                }

                // F2-3: min_area_rect 单窗口 / dedup_results=false / 单成员簇保留并变换 polyline，多成员合并清理
                cv::Mat rleMat(20, 20, CV_8UC1, cv::Scalar(0));
                cv::rectangle(rleMat, cv::Rect(2, 3, 10, 10), cv::Scalar(255), -1);
                const Json mrDet = Json::object({
                    {"category_id", 1},
                    {"category_name", "mr"},
                    {"score", 0.9},
                    {"bbox", Json::array({2.0, 3.0, 10.0, 10.0})},
                    {"with_bbox", true},
                    {"with_mask", true},
                    {"mask_rle", MatToMaskInfo(rleMat)},
                    {"extra_info", Json::object({
                        {"polyline", Json::array({
                            Json::array({2.0, 3.0}),
                            Json::array({12.0, 13.0})
                        })}
                    })}
                });
                const Json mrSingleIn = Json::array({Json::object({
                    {"type", "local"},
                    {"index", 0},
                    {"origin_index", 0},
                    {"image_id", winWrap.ImageId},
                    {"transform", st.ToJson()},
                    {"sample_results", Json::array({mrDet})}
                })});
                for (bool dedupFlag : {false, true}) {
                    auto smMr = slidingMergeFactory(14, "", Json::object({
                        {"dedup_results", dedupFlag},
                        {"merge_mode", "min_area_rect"}
                    }), nullptr);
                    const ModuleIO mrOut = smMr->Process({winWrap}, mrSingleIn);
                    check(mrOut.ResultList.size() == 1 && mrOut.ResultList[0].at("sample_results").size() == 1,
                          "F2-3 single-window min_area_rect emitted 1 item");
                    const Json& d = mrOut.ResultList[0].at("sample_results")[0];
                    check(d.contains("extra_info") && d.at("extra_info").contains("polyline") &&
                          d.at("extra_info").at("polyline")[0] == Json::array({102.0, 53.0}) &&
                          d.at("extra_info").at("polyline")[1] == Json::array({112.0, 63.0}),
                          "F2-3 single-target min_area_rect preserves and maps polyline");
                }

                // 多窗口（2 窗口，非零偏移）：w0 在 (100, 50)，w1 在 (140, 50)
                // w0 中孤立单成员簇必须保留并按 (+100, +50) 映射 polyline；跨窗合并簇必须清理局部几何
                cv::Mat img240(240, 240, CV_8UC3, cv::Scalar(0, 0, 0));
                cv::Mat win0Mat = img240(cv::Rect(100, 50, 80, 80)).clone();
                TransformationState st0 = TransformationState(240, 240).DeriveChild({1.0, 0.0, -100.0, 0.0, 1.0, -50.0}, 80, 80);
                st0.CropBox = {100, 50, 80, 80};
                ModuleImage w0(win0Mat, img240, st0, 0, "win-a");
                w0.SlidingMeta.Valid = true;
                w0.SlidingMeta.GridX = 0; w0.SlidingMeta.GridY = 0;
                w0.SlidingMeta.X = 100; w0.SlidingMeta.Y = 50; w0.SlidingMeta.W = 80; w0.SlidingMeta.H = 80;

                cv::Mat win1Mat = img240(cv::Rect(140, 50, 80, 80)).clone();
                TransformationState st1 = TransformationState(240, 240).DeriveChild({1.0, 0.0, -140.0, 0.0, 1.0, -50.0}, 80, 80);
                st1.CropBox = {140, 50, 80, 80};
                ModuleImage w1(win1Mat, img240, st1, 0, "win-b");
                w1.SlidingMeta.Valid = true;
                w1.SlidingMeta.GridX = 1; w1.SlidingMeta.GridY = 0;
                w1.SlidingMeta.X = 140; w1.SlidingMeta.Y = 50; w1.SlidingMeta.W = 80; w1.SlidingMeta.H = 80;

                // w0: 孤立框在局部 [5, 5, 10, 10] -> 全局 [105, 55, 10, 10]；重叠框跨越 w0/w1 接缝
                cv::Mat mIso(10, 10, CV_8UC1, cv::Scalar(255));
                cv::Mat mOv(20, 20, CV_8UC1, cv::Scalar(255));
                const Json isoDet = Json::object({
                    {"category_id", 1}, {"category_name", "iso"}, {"score", 0.9},
                    {"bbox", Json::array({5.0, 5.0, 10.0, 10.0})},
                    {"with_bbox", true}, {"with_mask", true}, {"mask_rle", MatToMaskInfo(mIso)},
                    {"extra_info", Json::object({{"polyline", Json::array({Json::array({5.0, 5.0}), Json::array({15.0, 15.0})})}})}
                });
                const Json ovDet0 = Json::object({
                    {"category_id", 1}, {"category_name", "ov"}, {"score", 0.95},
                    {"bbox", Json::array({35.0, 20.0, 20.0, 20.0})},
                    {"with_bbox", true}, {"with_mask", true}, {"mask_rle", MatToMaskInfo(mOv)},
                    {"polygon", Json::array({Json::array({35.0, 20.0}), Json::array({55.0, 20.0}), Json::array({55.0, 40.0})})},
                    {"extra_info", Json::object({{"polyline", Json::array({Json::array({35.0, 20.0}), Json::array({55.0, 40.0})})}})}
                });
                // 在 w1 本地坐标 [0, 20, 15, 20] -> 全局 [140, 70, 155, 90]，与 w0 全局 [135, 70, 155, 90] 合并成员数为 2
                cv::Mat mOv1(20, 15, CV_8UC1, cv::Scalar(255));
                const Json ovDet1 = Json::object({
                    {"category_id", 1}, {"category_name", "ov"}, {"score", 0.85},
                    {"bbox", Json::array({0.0, 20.0, 15.0, 20.0})},
                    {"with_bbox", true}, {"with_mask", true}, {"mask_rle", MatToMaskInfo(mOv1)},
                    {"extra_info", Json::object({{"polyline", Json::array({Json::array({0.0, 20.0}), Json::array({15.0, 40.0})})}})}
                });
                const Json multiMrIn = Json::array({
                    Json::object({{"type", "local"}, {"index", 0}, {"origin_index", 0}, {"image_id", w0.ImageId}, {"transform", st0.ToJson()}, {"sample_results", Json::array({isoDet, ovDet0})}}),
                    Json::object({{"type", "local"}, {"index", 1}, {"origin_index", 0}, {"image_id", w1.ImageId}, {"transform", st1.ToJson()}, {"sample_results", Json::array({ovDet1})}})
                });
                auto smMrMulti = slidingMergeFactory(15, "", Json::object({
                    {"dedup_results", true},
                    {"merge_mode", "min_area_rect"}
                }), nullptr);
                const ModuleIO multiMrOut = smMrMulti->Process({w0, w1}, multiMrIn);
                check(multiMrOut.ResultList.size() == 1 && multiMrOut.ResultList[0].at("sample_results").size() == 2,
                      "F2-3 multi-window min_area_rect keeps 1 single-cluster and 1 merged-cluster item");
                bool checkedIso = false, checkedOv = false;
                for (const auto& d : multiMrOut.ResultList[0].at("sample_results")) {
                    if (d.at("category_name") == "iso") {
                        checkedIso = true;
                        check(d.contains("extra_info") && d.at("extra_info").contains("polyline") &&
                              d.at("extra_info").at("polyline")[0] == Json::array({105.0, 55.0}) &&
                              d.at("extra_info").at("polyline")[1] == Json::array({115.0, 65.0}),
                              "F2-3 single-member cluster in non-zero multi-window maps polyline accurately");
                    } else if (d.at("category_name") == "ov") {
                        checkedOv = true;
                        check(!d.contains("polygon") && !d.contains("poly") &&
                              (!d.contains("extra_info") || !d.at("extra_info").contains("polyline")),
                              "F2-3 multi-member merged cluster clears stale local geometries");
                    }
                }
                check(checkedIso && checkedOv, "F2-3 checked both single-member and multi-member items");
            }

            // 3d. F2-2: rbox_correction 90 度旋转回正时同步更新旋转框角度、宽高及匹配 polygon/polyline
            {
                cv::Mat rimg(100, 100, CV_8UC3, cv::Scalar(0, 0, 0));
                const std::vector<double> rot2x3{0.0, 1.0, 0.0, -1.0, 0.0, 100.0};
                const TransformationState rotSt = TransformationState(100, 100).DeriveChild(rot2x3, 100, 100);
                ModuleImage rwrap(rimg, rimg, rotSt, 0, "img-rbox-corr");
                // 水平框 cx=20, cy=30, w=10, h=6, angle=0 -> 四角点 (15,27),(25,27),(25,33),(15,33)，主轴 (15,30)->(25,30)
                const Json rotDet = Json::object({
                    {"category_id", 1},
                    {"category_name", "rot"},
                    {"score", 0.9},
                    {"bbox", Json::array({20.0, 30.0, 10.0, 6.0, 0.0})},
                    {"with_bbox", true},
                    {"with_angle", true},
                    {"angle", 0.0},
                    {"polygon", Json::array({
                        Json::array({15.0, 27.0}),
                        Json::array({25.0, 27.0}),
                        Json::array({25.0, 33.0}),
                        Json::array({15.0, 33.0})
                    })},
                    {"extra_info", Json::object({
                        {"polyline", Json::array({
                            Json::array({15.0, 30.0}),
                            Json::array({25.0, 30.0})
                        })}
                    })}
                });
                const Json inArr = Json::array({Json::object({
                    {"type", "local"},
                    {"index", 0},
                    {"origin_index", 0},
                    {"image_id", rwrap.ImageId},
                    {"transform", rotSt.ToJson()},
                    {"sample_results", Json::array({rotDet})}
                })});
                auto corrMod = rboxCorrFactory(13, "", Json::object(), nullptr);
                const ModuleIO corrOut = corrMod->Process({rwrap}, inArr);
                check(corrOut.ResultList.size() == 1 && corrOut.ResultList[0].at("sample_results").size() == 1,
                      "F2-2 rbox_correction emitted 1 item");
                const Json& outDet = corrOut.ResultList[0].at("sample_results")[0];
                const double ncx = outDet.at("bbox")[0].get<double>();
                const double ncy = outDet.at("bbox")[1].get<double>();
                const double nw = outDet.at("bbox")[2].get<double>();
                const double nh = outDet.at("bbox")[3].get<double>();
                const double nang = outDet.at("bbox")[4].get<double>();
                check(std::abs(std::sin(nang)) > 0.999 && std::abs(nw - 10.0) < 1e-3 && std::abs(nh - 6.0) < 1e-3,
                      "F2-2 rbox_correction rotated box angle by ~90 deg while keeping w=10, h=6");
                check(std::abs(outDet.at("angle").get<double>() - nang) < 1e-9,
                      "F2-2 outDet angle matches bbox[4]");

                // 验证旋转框主轴与变换后的折线方向一致
                const double lx0 = outDet.at("extra_info").at("polyline")[0][0].get<double>();
                const double ly0 = outDet.at("extra_info").at("polyline")[0][1].get<double>();
                const double lx1 = outDet.at("extra_info").at("polyline")[1][0].get<double>();
                const double ly1 = outDet.at("extra_info").at("polyline")[1][1].get<double>();
                const double dx = lx1 - lx0;
                const double dy = ly1 - ly0;
                const double norm = std::hypot(dx, dy);
                check(norm > 9.9, "F2-2 transformed polyline length matches w=10");
                const double dot = (dx / norm) * std::cos(nang) + (dy / norm) * std::sin(nang);
                check(std::abs(dot) > 0.999, "F2-2 rbox angle aligns with transformed polyline/polygon");

                // 验证按更新后角度重建的四角点与变换后 polygon 一致
                const double cu = std::cos(nang), su = std::sin(nang);
                const double p0x = ncx - 0.5 * nw * cu - 0.5 * nh * (-su);
                const double p0y = ncy - 0.5 * nw * su - 0.5 * nh * cu;
                const double gx0 = outDet.at("polygon")[0][0].get<double>();
                const double gy0 = outDet.at("polygon")[0][1].get<double>();
                check(std::abs(p0x - gx0) < 1e-3 && std::abs(p0y - gy0) < 1e-3,
                      "F2-2 reconstructed rotated corner matches transformed polygon corner");
            }
        }

        // 4. H3: with_mask=false 下同框异掩膜保持不去重、同框同掩膜正常去重，检验具体保留标识且不泄露 _mask_identity
        {
            auto returnFactory = ModuleRegistry::Get("output/return_json");
            check(static_cast<bool>(returnFactory), "output/return_json registered");

            cv::Mat maskA(20, 20, CV_8UC1, cv::Scalar(0));
            maskA(cv::Rect(0, 0, 10, 4)).setTo(cv::Scalar(255));
            cv::Mat maskB(20, 20, CV_8UC1, cv::Scalar(0));
            maskB(cv::Rect(10, 16, 10, 4)).setTo(cv::Scalar(255));

            const std::string idA = MatToMaskIdentity(maskA);
            const std::string idB = MatToMaskIdentity(maskB);
            const Json rleA = MatToMaskInfo(maskA);
            check(!idA.empty() && !idB.empty() && idA != idB,
                  "H3 distinct masks produce distinct binary identities");
            check(MaskInfoToIdentity(rleA) == idA,
                  "H3 MatToMaskIdentity matches MaskInfoToIdentity");

            cv::Mat img(64, 64, CV_8UC3, cv::Scalar(0, 0, 0));
            std::vector<ModuleImage> images{
                ModuleImage(img, img, TransformationState(64, 64), 0, "img-h3")
            };

            auto makeEntry = [](const Json& det) {
                return Json::array({Json::object({
                    {"type", "local"},
                    {"index", 0},
                    {"origin_index", 0},
                    {"transform", nullptr},
                    {"sample_results", Json::array({det})}
                })});
            };
            const Json detA = Json::object({
                {"category_id", 2},
                {"category_name", "pad"},
                {"score", 0.95},
                {"area", 40.0},
                {"bbox", Json::array({10.0, 10.0, 20.0, 20.0})},
                {"with_bbox", true},
                {"with_mask", false},
                {"_mask_identity", idA}
            });
            Json detB = detA;
            detB["_mask_identity"] = idB;
            Json detARle = detA;
            detARle.erase("_mask_identity");
            detARle["mask_rle"] = rleA;

            ExecutionContext ctx;
            ctx.Set<Json>("infer_params", Json::object({{"with_mask", false}}));
            auto modA = returnFactory(20, "", Json::object(), &ctx);
            auto modB = returnFactory(21, "", Json::object(), &ctx);
            auto modARle = returnFactory(22, "", Json::object(), &ctx);
            modA->Process(images, makeEntry(detA));
            modB->Process(images, makeEntry(detB));
            modARle->Process(images, makeEntry(detARle));

            auto* typed = ctx.GetMutablePtr<std::vector<FlowFrontendByNodePayload>>("frontend_payloads_by_node");
            check(typed != nullptr && typed->size() == 3, "H3 3 payloads written");
            for (const auto& payload : *typed) {
                check(payload.Payload.ByImage.size() == 1 && payload.Payload.ByImage[0].Results.size() == 1,
                      "H3 each payload contains 1 item before dedup");
            }

            std::vector<FlowResultItem> deduped;
            FlowResultDedupIndex dedup;
            for (auto& p : *typed) {
                for (auto& r : p.Payload.ByImage[0].Results) {
                    dedup.TryAppendUnique(deduped, std::move(r));
                }
            }
            check(deduped.size() == 2 &&
                  deduped[0].InternalMaskIdentity == idA &&
                  deduped[1].InternalMaskIdentity == idB,
                  "H3 retains exact idA and idB identities while deduplicating duplicate mask");

            FlowBatchResult batch;
            batch.PerImageResults.push_back(std::move(deduped));
            const Json flowOut = std::move(batch).ToFlowRootJson();
            for (const auto& outItem : flowOut.at("result_list")) {
                check(!outItem.contains("_mask_identity") && !outItem.contains("mask_rle"),
                      "H3 _mask_identity and mask_rle never leak into serialized JSON");
            }
        }

        // 5. F5 + H4: FlowResultDedupIndex 与 nlohmann::json::dump() 严格对齐（含 Metadata vs Extra["metadata"] 与批量对照）
        {
            auto makeBaseItem = []() {
                FlowResultItem item;
                item.CategoryId = 1;
                item.CategoryName = "ok";
                item.Score = 0.5;
                item.Bbox = Json::array({1.0, 2.0, 3.0, 4.0});
                return item;
            };

            // 5a. F5: Metadata 与 Extra["metadata"] / Bbox 与 Extra["bbox"] 语义一致性
            {
                FlowResultItem a = makeBaseItem();
                a.Metadata = Json::object({{"a", 1}, {"s", "line\n\"quote\""}});
                FlowResultItem b = makeBaseItem();
                b.Extra["metadata"] = Json::object({{"a", 1}, {"s", "line\n\"quote\""}});
                check(a.ToJson().dump() == b.ToJson().dump(),
                      "F5 ToJson().dump() identical between Metadata and Extra[metadata]");
                check(dlcv_infer::flow::HashFlowResultItem(a) == dlcv_infer::flow::HashFlowResultItem(b) &&
                      dlcv_infer::flow::AreFlowResultItemsEqual(a, b),
                      "F5 hash and equality match ToJson().dump() for Metadata vs Extra[metadata]");

                FlowResultItem c;
                c.CategoryId = 1;
                c.CategoryName = "ok";
                c.Score = 0.5;
                c.Bbox = Json::array({1.0, 2.0, 3.0, 4.0});
                FlowResultItem d;
                d.CategoryId = 1;
                d.CategoryName = "ok";
                d.Score = 0.5;
                d.Bbox = Json();
                d.Extra["bbox"] = Json::array({1.0, 2.0, 3.0, 4.0});
                check(c.ToJson().dump() == d.ToJson().dump() &&
                      dlcv_infer::flow::HashFlowResultItem(c) == dlcv_infer::flow::HashFlowResultItem(d) &&
                      dlcv_infer::flow::AreFlowResultItemsEqual(c, d),
                      "F5 hash and equality match ToJson().dump() for Bbox vs Extra[bbox]");
            }

            // 5b. 批量样本与原始 ToJson().dump() 去重完全对照
            {
                std::vector<FlowResultItem> samples;
                {
                    FlowResultItem x = makeBaseItem();
                    x.Extra["v"] = static_cast<std::int64_t>(1);
                    x.Extra["nest"] = Json::object({{"k", "a\\b\t\"c\""}});
                    samples.push_back(x);
                }
                {
                    FlowResultItem x = makeBaseItem();
                    x.Extra["v"] = 1.0; // int 1 vs double 1.0
                    x.Extra["nest"] = Json::object({{"k", "a\\b\t\"c\""}});
                    samples.push_back(x);
                }
                {
                    FlowResultItem x = makeBaseItem();
                    x.Score = 0.0;
                    samples.push_back(x);
                }
                {
                    FlowResultItem x = makeBaseItem();
                    x.Score = -0.0;
                    samples.push_back(x);
                }
                {
                    FlowResultItem x = makeBaseItem();
                    x.Extra["id"] = (std::numeric_limits<std::uint64_t>::max)();
                    samples.push_back(x);
                }
                {
                    FlowResultItem x = makeBaseItem();
                    x.Extra["id"] = static_cast<std::int64_t>(-1);
                    samples.push_back(x);
                }
                {
                    FlowResultItem x = makeBaseItem();
                    x.Extra["id"] = static_cast<std::uint64_t>(7);
                    samples.push_back(x);
                }
                {
                    FlowResultItem x = makeBaseItem();
                    x.Extra["id"] = static_cast<std::int64_t>(7);
                    samples.push_back(x);
                }
                {
                    FlowResultItem x = makeBaseItem();
                    x.Score = std::numeric_limits<double>::quiet_NaN();
                    x.Extra["v"] = std::numeric_limits<double>::infinity();
                    samples.push_back(x);
                }
                {
                    FlowResultItem x = makeBaseItem();
                    x.Score = std::numeric_limits<double>::infinity();
                    x.Extra["v"] = nullptr;
                    samples.push_back(x);
                }
                {
                    FlowResultItem x = makeBaseItem();
                    x.Metadata = Json::object({{"m", 1}});
                    samples.push_back(x);
                }
                {
                    FlowResultItem x = makeBaseItem();
                    x.Extra["metadata"] = Json::object({{"m", 1}});
                    samples.push_back(x);
                }

                FlowResultDedupIndex dedup;
                std::vector<FlowResultItem> fastKept;
                std::unordered_set<std::string> dumpSeen;
                std::vector<std::string> dumpKept;
                for (const auto& s : samples) {
                    dedup.TryAppendUnique(fastKept, s);
                    const std::string dumped = s.ToJson().dump();
                    if (dumpSeen.insert(dumped).second) {
                        dumpKept.push_back(dumped);
                    }
                }
                check(fastKept.size() == dumpKept.size(),
                      "H4+F5 batch dedup count matches ToJson().dump()");
                for (size_t i = 0; i < fastKept.size(); ++i) {
                    check(fastKept[i].ToJson().dump() == dumpKept[i],
                          "H4+F5 batch dedup sequence matches ToJson().dump() at i=" + std::to_string(i));
                }

                // 非法 UTF-8 退回不抛出、不合并
                FlowResultItem u1 = makeBaseItem();
                u1.CategoryName = std::string("\xFF\xFE");
                FlowResultItem u2 = u1;
                std::vector<FlowResultItem> outUtf8;
                FlowResultDedupIndex dedupUtf8;
                check(dedupUtf8.TryAppendUnique(outUtf8, u1) && dedupUtf8.TryAppendUnique(outUtf8, u2) &&
                      outUtf8.size() == 2,
                      "H4 invalid UTF-8 skips dedup safely without throwing");
            }
        }

        // 6. F3 + M1: 嵌套子流程（包括 model_info.pipeline）批量上限隔离 + 像素深度分桶隔离
        {
            const Json onlyNestedPipeline = Json::object({
                {"model_info", Json::object({
                    {"pipeline", Json::array({
                        Json::object({
                            {"supports_variable_size_batch", true},
                            {"max_batch_size", 32}
                        })
                    })}
                })}
            });
            check(!dlcv_infer::flow::detail::ReadModelSupportsVariableSizeBatch(onlyNestedPipeline),
                  "F3 nested model_info.pipeline supports_variable_size_batch=true ignored");
            check(dlcv_infer::flow::detail::FindModelBatchLimit(onlyNestedPipeline) == 1,
                  "F3 nested model_info.pipeline max_batch_size falls back conservatively to 1");

            const Json explicitWithNested = Json::object({
                {"model_info", Json::object({
                    {"max_batch_size", 4},
                    {"supports_variable_size_batch", true},
                    {"pipeline", Json::array({
                        Json::object({{"max_batch_size", 32}})
                    })}
                })}
            });
            check(dlcv_infer::flow::detail::FindModelBatchLimit(explicitWithNested) == 4,
                  "F3 explicit model_info.max_batch_size=4 preserved over nested pipeline");
            check(dlcv_infer::flow::detail::ReadModelSupportsVariableSizeBatch(explicitWithNested),
                  "F3 explicit model_info.supports_variable_size_batch=true respected");

            // F3 绕过路径：input_shapes.pipeline 与 training.batch_size 均不得误用，保守回退为 1
            const Json inputShapesBypass = Json::object({
                {"model_info", Json::object({
                    {"input_shapes", Json::object({
                        {"pipeline", Json::object({{"max_batch_size", 32}})}
                    })}
                })}
            });
            check(dlcv_infer::flow::detail::FindModelBatchLimit(inputShapesBypass) == 1,
                  "F3 model_info.input_shapes.pipeline.max_batch_size falls back conservatively to 1");

            const Json trainingBypass = Json::object({
                {"training", Json::object({{"batch_size", 32}})}
            });
            check(dlcv_infer::flow::detail::FindModelBatchLimit(trainingBypass) == 1,
                  "F3 training.batch_size falls back conservatively to 1");

            // F3 三维 HWC max_shape 与 input_shapes.validation.batch_size 均不得放大批量上限
            const Json hwcShapeWithExplicit1 = Json::object({
                {"model_info", Json::object({
                    {"max_batch_size", 1},
                    {"input_shapes", Json::object({
                        {"input", Json::object({{"max_shape", Json::array({640, 640, 3})}})}
                    })}
                })}
            });
            check(dlcv_infer::flow::detail::FindModelBatchLimit(hwcShapeWithExplicit1) == 1,
                  "F3 3D HWC [640,640,3] max_shape must not inflate max_batch_size=1");

            const Json hwcShapeOnly = Json::object({
                {"model_info", Json::object({
                    {"input_shapes", Json::object({
                        {"input", Json::object({{"max_shape", Json::array({640, 640, 3})}})}
                    })}
                })}
            });
            check(dlcv_infer::flow::detail::FindModelBatchLimit(hwcShapeOnly) == 1,
                  "F3 3D HWC [640,640,3] without batch dim falls back to 1");

            const Json validationBypass = Json::object({
                {"model_info", Json::object({
                    {"input_shapes", Json::object({
                        {"validation", Json::object({{"batch_size", 32}})}
                    })}
                })}
            });
            check(dlcv_infer::flow::detail::FindModelBatchLimit(validationBypass) == 1,
                  "F3 input_shapes.validation.batch_size=32 falls back conservatively to 1");

            const Json inputShapes4DPipelineBypass = Json::object({
                {"model_info", Json::object({
                    {"input_shapes", Json::object({
                        {"pipeline", Json::object({{"max_shape", Json::array({32, 3, 640, 640})}})}
                    })}
                })}
            });
            check(dlcv_infer::flow::detail::FindModelBatchLimit(inputShapes4DPipelineBypass) == 1,
                  "F3 model_info.input_shapes.pipeline.max_shape 4D is still excluded and falls back to 1");

            const Json explicitModelInfoBeatsRootShape = Json::object({
                {"input_shapes", Json::object({
                    {"input", Json::object({{"max_shape", Json::array({8, 3, 640, 640})}})}
                })},
                {"model_info", Json::object({
                    {"max_batch_size", 1}
                })}
            });
            check(dlcv_infer::flow::detail::FindModelBatchLimit(explicitModelInfoBeatsRootShape) == 1,
                  "F3 explicit model_info.max_batch_size=1 is not overridden by root input_shapes");

            const Json nchwShape4D = Json::object({
                {"model_info", Json::object({
                    {"input_shapes", Json::object({
                        {"input", Json::object({{"max_shape", Json::array({8, 3, 640, 640})}})}
                    })}
                })}
            });
            check(dlcv_infer::flow::detail::FindModelBatchLimit(nchwShape4D) == 8,
                  "F3 valid 4D NCHW [8,3,640,640] max_shape extracts batch limit 8");

            // 像素深度隔离：8U 与 16U 单通道不得混批，同深度异尺寸开启异构批量时同桶
            cv::Mat m8(480, 640, CV_8UC1);
            cv::Mat m16(480, 640, CV_16UC1);
            cv::Mat m8b(600, 800, CV_8UC1);
            check(dlcv_infer::flow::detail::MakeDetBucketKey(true, m8) !=
                  dlcv_infer::flow::detail::MakeDetBucketKey(true, m16),
                  "F3 CV_8UC1 vs CV_16UC1 separated in variable-size batch buckets");
            check(dlcv_infer::flow::detail::MakeDetBucketKey(true, m8) ==
                  dlcv_infer::flow::detail::MakeDetBucketKey(true, m8b),
                  "F3 same-depth variable sizes share variable-size batch bucket");
            check(dlcv_infer::flow::detail::MakeDetBucketKey(false, m8) !=
                  dlcv_infer::flow::detail::MakeDetBucketKey(false, m8b),
                  "F3 fixed-size bucket separates different resolutions");
        }

        // 7. F6 + M2: MaskRleUtils 非连续 ROI / 非 8U / 超长游程拆分 / 饱和面积与过滤一致性
        {
            cv::Mat full(16, 20, CV_8UC1, cv::Scalar(0));
            full(cv::Rect(3, 2, 7, 5)).setTo(cv::Scalar(200));
            cv::Mat roi = full(cv::Rect(2, 1, 10, 8));
            check(!roi.isContinuous(), "M2 ROI mat is non-continuous");
            const Json rleRoi = MatToMaskInfo(roi);
            const cv::Mat decodedRoi = MaskInfoToMat(rleRoi);
            cv::Mat expectedRoi(roi.size(), CV_8UC1, cv::Scalar(0));
            expectedRoi.setTo(cv::Scalar(255), roi != 0);
            check(cv::countNonZero(decodedRoi != expectedRoi) == 0,
                  "M2 non-continuous CV_8UC1 ROI RLE round-trip exact");

            cv::Mat mask16(8, 8, CV_16UC1, cv::Scalar(0));
            mask16.at<std::uint16_t>(2, 3) = 500;
            const cv::Mat dec16 = MaskInfoToMat(MatToMaskInfo(mask16));
            check(cv::countNonZero(dec16) == 1 && dec16.at<unsigned char>(2, 3) == 255,
                  "M2 CV_16UC1 fallback RLE round-trip exact");

            std::vector<int> splitRuns;
            const long long bigZeroRun = static_cast<long long>((std::numeric_limits<int>::max)()) + 123LL;
            dlcv_infer::flow::AppendRleRun(splitRuns, bigZeroRun);
            check(splitRuns.size() == 3 &&
                  splitRuns[0] == (std::numeric_limits<int>::max)() &&
                  splitRuns[1] == 0 &&
                  splitRuns[2] == 123,
                  "M2 AppendRleRun splits >INT_MAX run without int overflow");

            // F6: 异常超长游程面积计算不溢出且与解码像素数一致
            const Json overflowAreaInfo = Json::object({
                {"width", 10},
                {"height", 10},
                {"runs", Json::array({
                    0,
                    static_cast<std::int64_t>((std::numeric_limits<std::int64_t>::max)()),
                    0,
                    10
                })}
            });
            const cv::Mat decodedOverflow = MaskInfoToMat(overflowAreaInfo);
            const double calcArea = CalculateMaskArea(overflowAreaInfo);
            check(calcArea == 100.0 &&
                  calcArea == static_cast<double>(cv::countNonZero(decodedOverflow)),
                  "F6 CalculateMaskArea clamps huge run to total pixels matching MaskInfoToMat");

            // F6: 超 LLONG_MAX / ULLONG_MAX 十进制字符串饱和与非数值拒绝
            const Json strOverflowAreaInfo = Json::object({
                {"width", 10},
                {"height", 10},
                {"runs", Json::array({0, "9223372036854775808"})}
            });
            check(CalculateMaskArea(strOverflowAreaInfo) == 100.0 &&
                  cv::countNonZero(MaskInfoToMat(strOverflowAreaInfo)) == 100,
                  "F6 string run >LLONG_MAX saturates identically to unsigned integer");

            const Json strHugeAreaInfo = Json::object({
                {"width", 10},
                {"height", 10},
                {"runs", Json::array({0, "99999999999999999999999999"})}
            });
            check(CalculateMaskArea(strHugeAreaInfo) == 100.0,
                  "F6 string run >ULLONG_MAX saturates cleanly to total pixels");

            long long parsedBad = 0;
            check(!dlcv_infer::flow::TryReadLongLike(Json("-9223372036854775809"), parsedBad) &&
                  !dlcv_infer::flow::TryReadLongLike(Json("12abc"), parsedBad) &&
                  !dlcv_infer::flow::TryReadLongLike(Json(""), parsedBad),
                  "F6 TryReadLongLike rejects overflowing negative and invalid strings");

            const Json hugeUnsignedRunInfo = Json::object({
                {"width", 10},
                {"height", 10},
                {"runs", Json::array({
                    static_cast<std::uint64_t>((std::numeric_limits<std::uint64_t>::max)()),
                    10
                })}
            });
            const cv::Mat clampedZero = MaskInfoToMat(hugeUnsignedRunInfo);
            check(clampedZero.rows == 10 && clampedZero.cols == 10 &&
                  cv::countNonZero(clampedZero) == 0 &&
                  CalculateMaskArea(hugeUnsignedRunInfo) == 0.0,
                  "F6 uint64_max zero run clamps safely for both MaskInfoToMat and CalculateMaskArea");

            // 超长游程参与 result_filter_advanced 面积过滤
            auto filterFactory = ModuleRegistry::Get("post_process/result_filter_advanced");
            check(static_cast<bool>(filterFactory), "F6 result_filter_advanced registered");
            cv::Mat fimg(20, 20, CV_8UC3, cv::Scalar(0, 0, 0));
            std::vector<ModuleImage> fimages{
                ModuleImage(fimg, fimg, TransformationState(20, 20), 0, "img-f6")
            };
            auto filterMod = filterFactory(29, "", Json::object({
                {"enable_mask_area", true},
                {"mask_area_min", 50.0},
                {"mask_area_max", 120.0}
            }), nullptr);
            const ModuleIO fOut = filterMod->Process(fimages, Json::array({Json::object({
                {"type", "local"},
                {"index", 0},
                {"origin_index", 0},
                {"transform", nullptr},
                {"sample_results", Json::array({Json::object({
                    {"category_id", 1},
                    {"category_name", "bigrun"},
                    {"score", 0.9},
                    {"bbox", Json::array({0.0, 0.0, 10.0, 10.0})},
                    {"mask_rle", overflowAreaInfo}
                })})}
            })}));
            check(fOut.ResultList.size() == 1 && fOut.ResultList[0].at("sample_results").size() == 1,
                  "F6 saturated CalculateMaskArea passes [50, 120] mask_area filter");
        }

        // 8. F7 + M3: BBoxIoUDedupModule 使用真实参数 per_category，并校验具体保留对象与顺序
        {
            auto dedupFactory = ModuleRegistry::Get("post_process/bbox_iou_dedup");
            check(static_cast<bool>(dedupFactory), "bbox_iou_dedup registered");

            cv::Mat img(128, 128, CV_8UC3, cv::Scalar(0, 0, 0));
            std::vector<ModuleImage> images{
                ModuleImage(img, img, TransformationState(128, 128), 0, "img-m3")
            };

            const Json detNeg1 = Json::object({
                {"category_id", static_cast<std::int64_t>(-1)},
                {"category_name", "same"},
                {"score", 0.9},
                {"bbox", Json::array({10.0, 10.0, 20.0, 20.0})}
            });
            const Json detU64Max = Json::object({
                {"category_id", (std::numeric_limits<std::uint64_t>::max)()},
                {"category_name", "same"},
                {"score", 0.8},
                {"bbox", Json::array({10.0, 10.0, 20.0, 20.0})}
            });
            const Json inEntries = Json::array({Json::object({
                {"type", "local"},
                {"index", 0},
                {"origin_index", 0},
                {"transform", nullptr},
                {"sample_results", Json::array({detNeg1, detU64Max})}
            })});

            auto dedupPerCat = dedupFactory(30, "", Json::object({
                {"iou_threshold", 0.5},
                {"per_category", true},
                {"keep_strategy", "high_confidence"}
            }), nullptr);
            const ModuleIO outPerCat = dedupPerCat->Process(images, inEntries);
            check(outPerCat.ResultList.size() == 1 &&
                  outPerCat.ResultList[0].at("sample_results").size() == 2 &&
                  outPerCat.ResultList[0].at("sample_results")[0].at("category_id").get<std::int64_t>() == -1 &&
                  outPerCat.ResultList[0].at("sample_results")[1].at("category_id").get<std::uint64_t>() ==
                      (std::numeric_limits<std::uint64_t>::max)(),
                  "M3 per_category=true keeps both -1 and uint64_max");

            auto dedupCrossCat = dedupFactory(31, "", Json::object({
                {"iou_threshold", 0.5},
                {"per_category", false},
                {"keep_strategy", "high_confidence"}
            }), nullptr);
            const ModuleIO outCrossCat = dedupCrossCat->Process(images, inEntries);
            check(outCrossCat.ResultList.size() == 1 &&
                  outCrossCat.ResultList[0].at("sample_results").size() == 1 &&
                  outCrossCat.ResultList[0].at("sample_results")[0].at("category_id").get<std::int64_t>() == -1,
                  "F7 per_category=false merges overlapping cross-category boxes to top score");

            // 空间网格边界 63 / 64 / 65 + 负坐标：验证具体保留对象与顺序
            for (int nBoxes : {63, 64, 65}) {
                Json dets = Json::array();
                std::vector<int> expectedKeptIds;
                for (int k = 0; k < nBoxes; ++k) {
                    const bool isDup = (k % 2 == 1);
                    const int group = isDup ? (k - 1) : k;
                    const double baseX = (group == 0) ? -15.0 : static_cast<double>(group * 20);
                    dets.push_back(Json::object({
                        {"category_id", 1},
                        {"category_name", "c"},
                        {"score", isDup ? 0.4 : (0.95 - 0.001 * k)},
                        {"bbox", Json::array({baseX, -5.0, 10.0, 10.0})},
                        {"extra_info", Json::object({{"box_seq", k}})}
                    }));
                    if (!isDup) expectedKeptIds.push_back(k);
                }
                const Json gridIn = Json::array({Json::object({
                    {"type", "local"},
                    {"index", 0},
                    {"origin_index", 0},
                    {"transform", nullptr},
                    {"sample_results", std::move(dets)}
                })});
                const ModuleIO gridOut = dedupPerCat->Process(images, gridIn);
                const auto& keptArr = gridOut.ResultList[0].at("sample_results");
                check(keptArr.size() == expectedKeptIds.size(),
                      "M3 spatial grid threshold exact count at n=" + std::to_string(nBoxes));
                for (size_t i = 0; i < expectedKeptIds.size(); ++i) {
                    check(keptArr[i].at("extra_info").at("box_seq").get<int>() == expectedKeptIds[i],
                          "F7 spatial grid retained exact winner and order at i=" + std::to_string(i));
                }
            }
        }

        // 9. H5 / M4: MaskToRBoxModule 并行(>=16)与串行(<16)双精度逐位完全一致 + 异常 mask_rle 跳过
        {
            auto rboxFactory = ModuleRegistry::Get("post_process/mask_to_rbox");
            check(static_cast<bool>(rboxFactory), "mask_to_rbox registered");

            auto makeMaskDet = [](int idx) {
                cv::Mat m(24, 24, CV_8UC1, cv::Scalar(0));
                const int w = 6 + (idx % 7);
                const int h = 4 + ((idx * 3) % 8);
                cv::rectangle(m, cv::Rect(2, 3, w, h), cv::Scalar(255), -1);
                Json rle = MatToMaskInfo(m);
                return Json::object({
                    {"category_id", 1},
                    {"category_name", "chip_" + std::to_string(idx)},
                    {"score", 0.8 + 0.001 * idx},
                    {"bbox", Json::array({static_cast<double>(idx * 30), 10.0, 24.0, 24.0})},
                    {"with_bbox", true},
                    {"with_mask", true},
                    {"mask_rle", std::move(rle)},
                    {"_mask_identity", "stale_identity"}
                });
            };

            cv::Mat img(128, 800, CV_8UC3, cv::Scalar(0, 0, 0));
            std::vector<ModuleImage> images{
                ModuleImage(img, img, TransformationState(800, 128), 0, "img-rbox")
            };

            Json parallelDets = Json::array();
            for (int i = 0; i < 20; ++i) {
                parallelDets.push_back(makeMaskDet(i));
            }

            auto rboxMod = rboxFactory(40, "", Json::object(), nullptr);
            const ModuleIO parallelOut = rboxMod->Process(images, Json::array({Json::object({
                {"type", "local"},
                {"index", 0},
                {"origin_index", 0},
                {"transform", nullptr},
                {"sample_results", parallelDets}
            })}));
            check(parallelOut.ResultList.size() == 1 &&
                  parallelOut.ResultList[0].at("sample_results").size() == 20,
                  "H5 parallel MaskToRBox outputs 20 items in exact count");

            Json serialCombined = Json::array();
            for (int start : {0, 15}) {
                const int end = std::min(20, start + 15);
                Json chunk = Json::array();
                for (int i = start; i < end; ++i) chunk.push_back(parallelDets[static_cast<size_t>(i)]);
                const ModuleIO serialOut = rboxMod->Process(images, Json::array({Json::object({
                    {"type", "local"},
                    {"index", 0},
                    {"origin_index", 0},
                    {"transform", nullptr},
                    {"sample_results", std::move(chunk)}
                })}));
                for (const auto& d : serialOut.ResultList[0].at("sample_results")) {
                    serialCombined.push_back(d);
                }
            }

            const auto& pArr = parallelOut.ResultList[0].at("sample_results");
            check(pArr.size() == serialCombined.size(), "H5 parallel vs serial item count matches");
            for (size_t i = 0; i < pArr.size(); ++i) {
                const Json& pd = pArr[i];
                const Json& sd = serialCombined[i];
                check(pd.at("category_name") == sd.at("category_name"), "H5 order preserved");
                check(!pd.contains("mask_rle") && !pd.contains("_mask_identity") &&
                      pd.value("with_angle", false),
                      "H5 MaskToRBox erases mask_rle and _mask_identity cleanly");
                check(pd.at("bbox").size() == 5 && sd.at("bbox").size() == 5, "H5 rbox size == 5");
                for (size_t k = 0; k < 5; ++k) {
                    check(DoubleBits(pd.at("bbox")[k].get<double>()) ==
                          DoubleBits(sd.at("bbox")[k].get<double>()),
                          "F7 MaskToRBox parallel bbox double bits match serial exactly");
                }
                check(DoubleBits(pd.at("angle").get<double>()) ==
                      DoubleBits(sd.at("angle").get<double>()),
                      "F7 MaskToRBox parallel angle double bits match serial exactly");
            }

            // H5 / M4: 并行工作线程异常传播、单核/并行均稳定无误报，以及线程创建失败串行回退
            {
                std::atomic<int> nonThrowCompleted{0};
                bool caughtWorkerErr = false;
                try {
                    dlcv_infer::flow::detail::RunIndexedWorkers(20, 16, [&](size_t idx) {
                        if (idx == 13) {
                            throw std::runtime_error("injected_worker_error");
                        }
                        ++nonThrowCompleted;
                    });
                } catch (const std::runtime_error& e) {
                    caughtWorkerErr = (std::string(e.what()) == "injected_worker_error");
                }
                check(caughtWorkerErr && nonThrowCompleted.load() >= 13 && nonThrowCompleted.load() <= 19,
                      "H5/M4 worker exception propagates cleanly in both parallel and single-thread fallback");

                // 注入线程创建失败（workerIndex == 1 抛出 system_error），验证全部 20 项串行兜底完成
                std::vector<int> doneFlags(20, 0);
                std::atomic<int> spawnedCount{0};
                dlcv_infer::flow::detail::RunIndexedWorkersWithSpawner(
                    20,
                    16,
                    [&](size_t idx) { doneFlags[idx] = 1; },
                    [&](size_t workerIndex, auto&& task) -> std::thread {
                        if (workerIndex >= 1) {
                            throw std::system_error(
                                std::make_error_code(std::errc::resource_unavailable_try_again));
                        }
                        ++spawnedCount;
                        return std::thread(std::forward<decltype(task)>(task));
                    },
                    true);
                int completedAll = 0;
                for (int f : doneFlags) completedAll += f;
                check(spawnedCount.load() == 1 && completedAll == 20,
                      "H5/M4 std::system_error on worker spawn falls back to serial completion for all remaining items");

                // 第 0 个已派生线程抛异常 + 第 1 个线程创建失败（若真实系统在 worker0 即失败，精确校验串行回退计数）
                std::atomic<int> fallbackRan{0};
                std::atomic<bool> firstWorkerSpawned{false};
                bool caughtWithSpawnFail = false;
                try {
                    dlcv_infer::flow::detail::RunIndexedWorkersWithSpawner(
                        20,
                        16,
                        [&](size_t idx) {
                            if (idx == 2) throw std::runtime_error("worker0_boom");
                            ++fallbackRan;
                        },
                        [&](size_t workerIndex, auto&& task) -> std::thread {
                            if (workerIndex >= 1) {
                                throw std::system_error(
                                    std::make_error_code(std::errc::resource_unavailable_try_again));
                            }
                            std::thread th(std::forward<decltype(task)>(task));
                            firstWorkerSpawned.store(true);
                            return th;
                        },
                        true);
                } catch (const std::runtime_error& e) {
                    caughtWithSpawnFail = (std::string(e.what()) == "worker0_boom");
                }
                const int ranCount = fallbackRan.load();
                const bool partialSpawnCountOk = firstWorkerSpawned.load()
                    ? (ranCount == 17 || ranCount == 18)
                    : (ranCount == 2);
                check(caughtWithSpawnFail && partialSpawnCountOk,
                      "H5/M4 worker0 exception propagates cleanly with exact partial/serial item count");

                // 确定性零线程退化路径：workerIndex == 0 即抛 system_error，验证全部 20 项串行完成及 idx==2 异常传播
                std::vector<int> zeroThreadDone(20, 0);
                dlcv_infer::flow::detail::RunIndexedWorkersWithSpawner(
                    20,
                    16,
                    [&](size_t idx) { zeroThreadDone[idx] = 1; },
                    [&](size_t /*workerIndex*/, auto&& /*task*/) -> std::thread {
                        throw std::system_error(
                            std::make_error_code(std::errc::resource_unavailable_try_again));
                    },
                    true);
                int zeroThreadTotal = 0;
                for (int f : zeroThreadDone) zeroThreadTotal += f;
                check(zeroThreadTotal == 20, "H5/M4 zero-thread fallback completes all 20 items serially");

                std::atomic<int> zeroErrCount{0};
                bool caughtZeroErr = false;
                try {
                    dlcv_infer::flow::detail::RunIndexedWorkersWithSpawner(
                        20,
                        16,
                        [&](size_t idx) {
                            if (idx == 2) throw std::runtime_error("zero_thread_boom");
                            ++zeroErrCount;
                        },
                        [&](size_t /*workerIndex*/, auto&& /*task*/) -> std::thread {
                            throw std::system_error(
                                std::make_error_code(std::errc::resource_unavailable_try_again));
                        },
                        true);
                } catch (const std::runtime_error& e) {
                    caughtZeroErr = (std::string(e.what()) == "zero_thread_boom");
                }
                check(caughtZeroErr && zeroErrCount.load() == 2,
                      "H5/M4 zero-thread deterministic fallback runs [0,2) then propagates exception");
            }
        }

        std::cout << "flow-perf-regression-selftest passed: " << checks << " assertions" << std::endl;
        return 0;
    } catch (const std::exception& ex) {
        std::cerr << ex.what() << std::endl;
        return 1;
    }
}

} // namespace dlcv_flow_perf_test
