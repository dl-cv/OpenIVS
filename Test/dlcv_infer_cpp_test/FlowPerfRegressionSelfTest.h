#pragma once

#include <cmath>
#include <cstdint>
#include <limits>
#include <memory>
#include <stdexcept>
#include <string>
#include <vector>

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
using dlcv_infer::flow::CompiledChannelBinding;
using dlcv_infer::flow::CompiledNodePlan;
using dlcv_infer::flow::ExecutionContext;
using dlcv_infer::flow::FlowBatchResult;
using dlcv_infer::flow::FlowFrontendByNodePayload;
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

inline int RunFlowPerfRegressionSelfTest() {
    int checks = 0;
    auto check = [&](bool cond, const std::string& msg) {
        if (!cond) {
            throw std::runtime_error("flow-perf-regression-selftest failed: " + msg);
        }
        ++checks;
    };

    try {
        // 1. H1 + L1: 静态下游掩膜分析、运行时属性覆盖与无结果消费旁路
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

            // 模拟 RunCompiled 的会话级属性覆盖（不得修改共享 plan[1].BaseProperties）
            std::vector<std::unique_ptr<BaseModule>> sessionMods(3);
            sessionMods[1] = filterFactory(2, "", Json::object({{"enable_mask_area", true}}), nullptr);
            dlcv_infer::flow::detail::ComputeDownstreamMaskRequirements(plan, &sessionMods, reqAlways, reachesOut);
            check(reqAlways[0] == 1 && reachesOut[0] == 1,
                  "H1 runtime override enable_mask_area=true -> needsAlways=true");
            check(plan[1].BaseProperties.at("enable_mask_area").get<bool>() == false,
                  "H1 compiled plan must remain immutable");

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

            ExecutionContext ctx;
            ctx.Set<Json>("infer_params", Json::object({{"with_mask", false}}));
            check(!dlcv_infer::flow::detail::ShouldPreserveMaskInFlowPolicy(true, false, true, &ctx),
                  "with_mask=false + needsAlways=false skips mask");
            check(dlcv_infer::flow::detail::ShouldPreserveMaskInFlowPolicy(true, true, true, &ctx),
                  "H1 runtime needsAlways=true overrides with_mask=false");
            check(!dlcv_infer::flow::detail::ShouldPreserveMaskInFlowPolicy(true, false, false, &ctx),
                  "unreachable output skips mask");
        }

        // 2. H2: OutputModules polygon 变换解耦 with_mask=false（对齐与非对齐路径）
        {
            auto returnFactory = ModuleRegistry::Get("output/return_json");
            check(static_cast<bool>(returnFactory), "output/return_json registered");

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

            // 2a. 对齐路径：transform:null + with_mask=false
            {
                ExecutionContext ctx;
                ctx.Set<Json>("infer_params", Json::object({{"with_mask", false}}));
                auto mod = returnFactory(10, "", Json::object(), &ctx);
                mod->Process(images, Json::array({alignedEntry}));
                auto* typed = ctx.GetMutablePtr<std::vector<FlowFrontendByNodePayload>>("frontend_payloads_by_node");
                check(typed != nullptr && typed->size() == 1 && typed->at(0).Payload.ByImage.size() == 1 &&
                      typed->at(0).Payload.ByImage[0].Results.size() == 1,
                      "H2 aligned path emitted 1 item");
                const FlowResultItem& item = typed->at(0).Payload.ByImage[0].Results[0];
                const Json j = item.ToJson();
                check(j.at("bbox") == Json::array({10, 20, 30, 40}),
                      "H2 aligned transform:null bbox matches");
                check(!j.contains("poly") && !j.contains("mask_rle") && !j.contains("_mask_identity"),
                      "H2 with_mask=false omits poly/mask_rle/_mask_identity");
            }

            // 2b. 非对齐路径（两条 entry）：polygon transform + with_mask=false
            {
                ExecutionContext ctx;
                ctx.Set<Json>("infer_params", Json::object({{"with_mask", false}}));
                auto mod = returnFactory(11, "", Json::object(), &ctx);
                mod->Process(images, Json::array({matchedEntry, Json::object({{"type", "other"}})}));
                auto* typed = ctx.GetMutablePtr<std::vector<FlowFrontendByNodePayload>>("frontend_payloads_by_node");
                check(typed != nullptr && typed->size() == 1 &&
                      typed->at(0).Payload.ByImage[0].Results.size() == 1,
                      "H2 matched path emitted 1 item");
                const Json j = typed->at(0).Payload.ByImage[0].Results[0].ToJson();
                check(j.at("bbox") == Json::array({60, 120, 80, 140}),
                      "H2 matched path transforms bbox using entry polygon transform even when with_mask=false");
                check(!j.contains("poly") && !j.contains("mask_rle"),
                      "H2 matched path omits poly when with_mask=false");
            }

            // 2c. 非对齐路径 with_mask=true：poly 输出也必须带映射坐标
            {
                ExecutionContext ctx;
                ctx.Set<Json>("infer_params", Json::object({{"with_mask", true}}));
                auto mod = returnFactory(12, "", Json::object(), &ctx);
                mod->Process(images, Json::array({matchedEntry, Json::object({{"type", "other"}})}));
                auto* typed = ctx.GetMutablePtr<std::vector<FlowFrontendByNodePayload>>("frontend_payloads_by_node");
                const Json j = typed->at(0).Payload.ByImage[0].Results[0].ToJson();
                check(j.contains("poly") && j.at("poly").is_array() && j.at("poly").size() == 1 &&
                      j.at("poly")[0][0] == Json::array({60.0, 120.0}),
                      "H2 matched path with_mask=true transforms poly");
            }
        }

        // 3. H3: with_mask=false 下同框异掩膜保持不去重、同框同掩膜正常去重，且不泄露 _mask_identity
        {
            auto returnFactory = ModuleRegistry::Get("output/return_json");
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

            std::vector<FlowResultItem> deduped;
            FlowResultDedupIndex dedup;
            for (auto& p : *typed) {
                for (auto& r : p.Payload.ByImage[0].Results) {
                    dedup.TryAppendUnique(deduped, std::move(r));
                }
            }
            check(deduped.size() == 2, "H3 keeps 2 distinct-mask identical-bbox items while deduplicating identical mask");

            FlowBatchResult batch;
            batch.PerImageResults.push_back(std::move(deduped));
            const Json flowOut = std::move(batch).ToFlowRootJson();
            for (const auto& outItem : flowOut.at("result_list")) {
                check(!outItem.contains("_mask_identity") && !outItem.contains("mask_rle"),
                      "H3 _mask_identity and mask_rle never leak into serialized JSON");
            }
        }

        // 4. H4: FlowResultDedupIndex 与 nlohmann::json::dump() 语义严格对齐
        {
            auto makeBaseItem = []() {
                FlowResultItem item;
                item.CategoryId = 1;
                item.CategoryName = "ok";
                item.Score = 0.5;
                item.Bbox = Json::array({1.0, 2.0, 3.0, 4.0});
                return item;
            };

            // 4a. 1 (int64) vs 1.0 (double) 不合并
            {
                FlowResultDedupIndex dedup;
                std::vector<FlowResultItem> out;
                FlowResultItem a = makeBaseItem();
                a.Extra["v"] = static_cast<std::int64_t>(1);
                FlowResultItem b = makeBaseItem();
                b.Extra["v"] = 1.0;
                check(dedup.TryAppendUnique(out, a), "H4 insert int 1");
                check(dedup.TryAppendUnique(out, b), "H4 double 1.0 must not match int 1");
                check(out.size() == 2, "H4 1 vs 1.0 keeps count=2");
            }

            // 4b. -0.0 vs +0.0（Score 与 Extra）不合并
            {
                FlowResultDedupIndex dedup;
                std::vector<FlowResultItem> out;
                FlowResultItem a = makeBaseItem();
                a.Score = 0.0;
                FlowResultItem b = makeBaseItem();
                b.Score = -0.0;
                check(dedup.TryAppendUnique(out, a) && dedup.TryAppendUnique(out, b) && out.size() == 2,
                      "H4 Score +0.0 vs -0.0 keeps count=2");

                FlowResultItem c = makeBaseItem();
                c.Extra["z"] = 0.0;
                FlowResultItem d = makeBaseItem();
                d.Extra["z"] = -0.0;
                std::vector<FlowResultItem> outExtra;
                FlowResultDedupIndex dedupExtra;
                check(dedupExtra.TryAppendUnique(outExtra, c) && dedupExtra.TryAppendUnique(outExtra, d) &&
                      outExtra.size() == 2,
                      "H4 Extra +0.0 vs -0.0 keeps count=2");
            }

            // 4c. NaN / Inf / null 语义一致（dump 均输出 null）
            {
                FlowResultDedupIndex dedup;
                std::vector<FlowResultItem> out;
                FlowResultItem a = makeBaseItem();
                a.Score = std::numeric_limits<double>::quiet_NaN();
                a.Extra["x"] = std::numeric_limits<double>::infinity();
                FlowResultItem b = makeBaseItem();
                b.Score = std::numeric_limits<double>::infinity();
                b.Extra["x"] = nullptr;
                check(dedup.TryAppendUnique(out, a), "H4 insert NaN/Inf item");
                check(!dedup.TryAppendUnique(out, b) && out.size() == 1,
                      "H4 NaN/Inf/null serialize identically to null and deduplicate");
            }

            // 4d. uint64_t vs int64_t：max vs -1 不冲突，7u vs 7 合并
            {
                FlowResultDedupIndex dedup;
                std::vector<FlowResultItem> out;
                FlowResultItem a = makeBaseItem();
                a.Extra["id"] = (std::numeric_limits<std::uint64_t>::max)();
                FlowResultItem b = makeBaseItem();
                b.Extra["id"] = static_cast<std::int64_t>(-1);
                check(dedup.TryAppendUnique(out, a) && dedup.TryAppendUnique(out, b) && out.size() == 2,
                      "H4 uint64 max vs -1 keeps count=2");

                FlowResultItem c = makeBaseItem();
                c.Extra["id"] = static_cast<std::uint64_t>(7);
                FlowResultItem d = makeBaseItem();
                d.Extra["id"] = static_cast<std::int64_t>(7);
                std::vector<FlowResultItem> outSame;
                FlowResultDedupIndex dedupSame;
                check(dedupSame.TryAppendUnique(outSame, c) && !dedupSame.TryAppendUnique(outSame, d) &&
                      outSame.size() == 1,
                      "H4 uint64(7) vs int64(7) dumps identically and deduplicates");
            }

            // 4e. 被标准字段覆盖的 Extra key 不影响去重；非法 UTF-8 安全退回且不崩溃
            {
                FlowResultDedupIndex dedup;
                std::vector<FlowResultItem> out;
                FlowResultItem a = makeBaseItem();
                a.Extra["bbox"] = "shadowed";
                FlowResultItem b = makeBaseItem();
                check(dedup.TryAppendUnique(out, a) && !dedup.TryAppendUnique(out, b) && out.size() == 1,
                      "H4 shadowed Extra[bbox] ignored cleanly");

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

        // 5. M1: supports_variable_size_batch 与 max_batch_size 仅读取模型级字段
        {
            const Json pipelineNested = Json::object({
                {"model_info", Json::object({{"max_batch_size", 2}})},
                {"pipeline", Json::array({
                    Json::object({
                        {"supports_variable_size_batch", true},
                        {"max_batch_size", 16}
                    })
                })}
            });
            check(!dlcv_infer::flow::detail::ReadModelSupportsVariableSizeBatch(pipelineNested),
                  "M1 nested pipeline supports_variable_size_batch=true must be ignored");
            check(dlcv_infer::flow::detail::FindModelBatchLimit(pipelineNested) == 2,
                  "M1 FindModelBatchLimit respects model_info over nested pipeline");

            const Json topLevelTrue = Json::object({
                {"model_info", Json::object({{"supports_variable_size_batch", true}})}
            });
            check(dlcv_infer::flow::detail::ReadModelSupportsVariableSizeBatch(topLevelTrue),
                  "M1 model_info.supports_variable_size_batch=true respected");
        }

        // 6. M2: MaskRleUtils CV_8UC1 / 非连续 ROI / 非 8U 类型 / 64 位超长游程拆分与解码
        {
            // 非连续子视图（ROI）往返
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

            // 非 CV_8UC1 回退路径
            cv::Mat mask16(8, 8, CV_16UC1, cv::Scalar(0));
            mask16.at<std::uint16_t>(2, 3) = 500;
            const cv::Mat dec16 = MaskInfoToMat(MatToMaskInfo(mask16));
            check(cv::countNonZero(dec16) == 1 && dec16.at<unsigned char>(2, 3) == 255,
                  "M2 CV_16UC1 fallback RLE round-trip exact");

            // 超大游程拆分与 64 位解码安全
            std::vector<int> splitRuns;
            const long long bigZeroRun = static_cast<long long>((std::numeric_limits<int>::max)()) + 123LL;
            dlcv_infer::flow::AppendRleRun(splitRuns, bigZeroRun);
            check(splitRuns.size() == 3 &&
                  splitRuns[0] == (std::numeric_limits<int>::max)() &&
                  splitRuns[1] == 0 &&
                  splitRuns[2] == 123,
                  "M2 AppendRleRun splits >INT_MAX run without int overflow");

            const Json hugeRunInfo = Json::object({
                {"width", 10},
                {"height", 10},
                {"runs", Json::array({
                    static_cast<std::uint64_t>((std::numeric_limits<std::uint64_t>::max)()),
                    10
                })}
            });
            const cv::Mat clamped = MaskInfoToMat(hugeRunInfo);
            check(clamped.rows == 10 && clamped.cols == 10 && cv::countNonZero(clamped) == 0,
                  "M2 MaskInfoToMat clamps uint64_max run safely without overflow");

            const Json u64RectInfo = Json::object({
                {"width", 8},
                {"height", 8},
                {"runs", Json::array({
                    static_cast<std::uint64_t>(18),
                    static_cast<std::uint64_t>(4),
                    static_cast<std::int64_t>(4),
                    static_cast<std::uint64_t>(4)
                })}
            });
            cv::RotatedRect rr;
            check(TryComputeMinAreaRectFromMaskInfo(u64RectInfo, rr) &&
                  rr.size.width > 0.0f && rr.size.height > 0.0f,
                  "M2 TryComputeMinAreaRectFromMaskInfo handles uint64/int64 runs");
        }

        // 7. M3: BBoxIoUDedupModule unsigned vs signed category_id 与空间网格边界（63/64/65）
        {
            auto dedupFactory = ModuleRegistry::Get("post_process/bbox_iou_dedup");
            check(static_cast<bool>(dedupFactory), "bbox_iou_dedup registered");

            cv::Mat img(128, 128, CV_8UC3, cv::Scalar(0, 0, 0));
            std::vector<ModuleImage> images{
                ModuleImage(img, img, TransformationState(128, 128), 0, "img-m3")
            };

            auto dedupMod = dedupFactory(30, "", Json::object({
                {"iou_threshold", 0.5},
                {"dedup_by_category", true}
            }), nullptr);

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
            const ModuleIO outM3 = dedupMod->Process(images, inEntries);
            check(outM3.ResultList.size() == 1 &&
                  outM3.ResultList[0].at("sample_results").size() == 2,
                  "M3 uint64_max vs -1 category_id must not collide");

            // 空间网格边界 63 / 64 / 65：每个位置放 1 个独立框 + 1 个重叠低分框验证一致性
            for (int nBoxes : {63, 64, 65}) {
                Json dets = Json::array();
                for (int k = 0; k < nBoxes; ++k) {
                    const double x = static_cast<double>(k * 20);
                    const bool isDup = (k % 2 == 1);
                    const double baseX = isDup ? static_cast<double>((k - 1) * 20) : x;
                    dets.push_back(Json::object({
                        {"category_id", 1},
                        {"category_name", "c"},
                        {"score", isDup ? 0.4 : 0.9},
                        {"bbox", Json::array({baseX, 0.0, 10.0, 10.0})}
                    }));
                }
                const Json gridIn = Json::array({Json::object({
                    {"type", "local"},
                    {"index", 0},
                    {"origin_index", 0},
                    {"transform", nullptr},
                    {"sample_results", std::move(dets)}
                })});
                const ModuleIO gridOut = dedupMod->Process(images, gridIn);
                const size_t expectedKept = static_cast<size_t>((nBoxes + 1) / 2);
                check(gridOut.ResultList[0].at("sample_results").size() == expectedKept,
                      "M3 spatial grid threshold exact at count=" + std::to_string(nBoxes));
            }
        }

        // 8. H5 / M4: MaskToRBoxModule 并行(>=16)与串行(<16)结果及顺序一致性 + 清理 _mask_identity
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
                    {"category_name", "chip"},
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

            // 拆成 15 + 5 走串行路径逐条对比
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
            check(pArr == serialCombined, "H5 parallel MaskToRBox matches serial path bit-for-bit");
            for (const auto& d : pArr) {
                check(!d.contains("mask_rle") && !d.contains("_mask_identity") &&
                      d.value("with_angle", false),
                      "H5 MaskToRBox erases mask_rle and _mask_identity cleanly");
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
