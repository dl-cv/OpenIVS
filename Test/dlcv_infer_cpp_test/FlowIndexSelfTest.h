#pragma once

#include <atomic>
#include <cmath>
#include <cstdint>
#include <fstream>
#include <iostream>
#include <set>
#include <stdexcept>
#include <string>
#include <thread>
#include <unordered_set>
#include <vector>

#ifdef _WIN32
#ifndef NOMINMAX
#define NOMINMAX
#endif
#include <Windows.h>
#endif

#include "flow/BaseModule.h"
#include "flow/FlowGraphModel.h"
#include "flow/FlowIndex.h"
#include "flow/FlowPayloadTypes.h"
#include "flow/ModuleRegistry.h"

namespace dlcv_flow_index_test {

using dlcv_infer::flow::ChannelMatcher;
using dlcv_infer::flow::ChannelMatchOptions;
using dlcv_infer::flow::ExecutionContext;
using dlcv_infer::flow::FlowFrontendByNodePayload;
using dlcv_infer::flow::FlowGraphModel;
using dlcv_infer::flow::FlowItem;
using dlcv_infer::flow::FlowRelations;
using dlcv_infer::flow::FlowResultLookup;
using dlcv_infer::flow::Json;
using dlcv_infer::flow::MakeLocalResult;
using dlcv_infer::flow::ModuleChannel;
using dlcv_infer::flow::ModuleImage;
using dlcv_infer::flow::ModuleIO;
using dlcv_infer::flow::ModuleRegistry;
using dlcv_infer::flow::PackedFlowChannel;
using dlcv_infer::flow::PackFlowItems;
using dlcv_infer::flow::TransformationState;
using dlcv_infer::flow::UnpackFlowItems;

inline Json MakeBoxDet(const std::string& category, double x, double y, double w, double h, double score = 0.95) {
    return Json::object({
        {"category_id", 1},
        {"category_name", category},
        {"score", score},
        {"area", w * h},
        {"bbox", Json::array({x, y, w, h})},
        {"with_bbox", true},
        {"with_angle", false},
        {"angle", -100.0},
        {"with_mask", false}
    });
}

inline int RunFlowIndexSelfTest() {
    int checks = 0;
    auto check = [&](bool cond, const std::string& msg) {
        if (!cond) throw std::runtime_error("flow-index-selftest failed: " + msg);
        ++checks;
    };

    try {
        // 1. 线程安全单调递增 image_id、DeriveCrop 与 DeriveTransform
        {
            const int threadCount = 4;
            const int perThread = 250;
            std::vector<std::vector<std::int64_t>> buckets(threadCount);
            std::vector<std::thread> threads;
            for (int t = 0; t < threadCount; ++t) {
                threads.emplace_back([&, t]() {
                    buckets[t].reserve(perThread);
                    for (int k = 0; k < perThread; ++k) {
                        buckets[t].push_back(dlcv_infer::flow::AllocateFlowImageId());
                    }
                });
            }
            for (auto& th : threads) th.join();
            std::unordered_set<std::int64_t> allIds;
            for (const auto& bucket : buckets) {
                for (std::int64_t id : bucket) {
                    check(id > 0, "allocated image_id must be positive");
                    check(allIds.insert(id).second, "allocated image_id must be unique across threads");
                }
            }
            check(allIds.size() == static_cast<size_t>(threadCount * perThread), "allocated image_id total count");

            const cv::Mat raw(200, 300, CV_8UC3, cv::Scalar(10, 20, 30));
            const TransformationState idState(300, 200);
            ModuleImage root(raw, raw, idState, 5, "root-uid");
            root.AffineImage = cv::Mat(20, 40, CV_8UC3, cv::Scalar(1, 2, 3));
            check(root.ImageId > 0 && root.ParentImageId == 0 && root.TargetId == root.ImageId,
                  "root ModuleImage ids");

            const Json rootMeta = root.ToMeta();
            check(rootMeta.value("image_id", static_cast<std::int64_t>(0)) == root.ImageId,
                  "ToMeta carries image_id");
            check(!rootMeta.contains("lineage"), "ToMeta must not expose lineage array");

            const TransformationState cropState = idState.DeriveChild({1, 0, -10, 0, 1, -20}, 80, 60);
            const ModuleImage crop = root.DeriveCrop(raw(cv::Rect(10, 20, 80, 60)).clone(), cropState, "crop-uid");
            check(crop.ImageId > root.ImageId && crop.ParentImageId == root.ImageId &&
                  crop.TargetId == crop.ImageId && crop.OriginalIndex == 5 && crop.UniqueId == "crop-uid",
                  "DeriveCrop assigns independent target_id and records parent_image_id");

            const TransformationState flipState = idState.DeriveChild({-1, 0, 299, 0, 1, 0}, 300, 200);
            const ModuleImage flipped = root.DeriveTransform(raw.clone(), flipState, true);
            check(flipped.ImageId > crop.ImageId && flipped.TargetId == root.TargetId &&
                  flipped.ParentImageId == root.ParentImageId && flipped.OriginalIndex == 5 &&
                  flipped.UniqueId == "root-uid" && !flipped.AffineImage.empty(),
                  "DeriveTransform shares target_id and parent_image_id");
        }

        // 2. MergeResults 按 image_id 去重且不改写 OriginalIndex 与 origin_index
        {
            const cv::Mat matA(100, 100, CV_8UC3, cv::Scalar(1, 2, 3));
            const cv::Mat matB(100, 100, CV_8UC3, cv::Scalar(4, 5, 6));
            const TransformationState st(100, 100);
            const ModuleImage imgA(matA, matA, st, 7);
            const ModuleImage imgB(matB, matB, st, 9);

            ExecutionContext ctx;
            auto mergeFactory = ModuleRegistry::Get("post_process/merge_results");
            check(static_cast<bool>(mergeFactory), "merge_results registered");
            auto merge = mergeFactory(1, "", Json::object(), &ctx);

            const Json resA1 = Json::array({MakeLocalResult(0, &imgA, Json::array({MakeBoxDet("A1", 10, 10, 20, 20)}))});
            const Json resA2 = Json::array({MakeLocalResult(0, &imgA, Json::array({MakeBoxDet("A2", 30, 30, 20, 20)}))});
            const Json resB1 = Json::array({MakeLocalResult(0, &imgB, Json::array({MakeBoxDet("B1", 15, 15, 20, 20)}))});
            merge->ExtraInputsIn.emplace_back(std::vector<ModuleImage>{imgA}, resA2);
            merge->ExtraInputsIn.emplace_back(std::vector<ModuleImage>{imgB}, resB1);

            const ModuleIO merged = merge->Process(std::vector<ModuleImage>{imgA}, resA1);
            check(merged.ImageList.size() == 2, "MergeResults deduplicated image count");
            check(merged.ImageList[0].ImageId == imgA.ImageId && merged.ImageList[0].OriginalIndex == 7,
                  "MergeResults preserves first image_id and OriginalIndex");
            check(merged.ImageList[1].ImageId == imgB.ImageId && merged.ImageList[1].OriginalIndex == 9,
                  "MergeResults preserves second image_id and OriginalIndex");
            check(merged.ResultList.size() == 3, "MergeResults merged result count");
            check(merged.ResultList[0].at("index") == 0 && merged.ResultList[0].at("origin_index") == 7 &&
                  merged.ResultList[0].at("image_id") == imgA.ImageId, "MergeResults entry 0");
            check(merged.ResultList[1].at("index") == 0 && merged.ResultList[1].at("origin_index") == 7 &&
                  merged.ResultList[1].at("image_id") == imgA.ImageId, "MergeResults entry 1");
            check(merged.ResultList[2].at("index") == 1 && merged.ResultList[2].at("origin_index") == 9 &&
                  merged.ResultList[2].at("image_id") == imgB.ImageId, "MergeResults entry 2");
        }

        // 3. FlowRelations 与 ChannelMatcher：优先级、兄弟裁图隔离、StampChannelOutputs 无悬空 ID
        {
            const cv::Mat raw(200, 200, CV_8UC3, cv::Scalar(0, 0, 0));
            const TransformationState st(200, 200);
            const ModuleImage root(raw, raw, st, 0);
            const ModuleImage cropA = root.DeriveCrop(raw(cv::Rect(0, 0, 80, 80)).clone(),
                                                      st.DeriveChild({1, 0, 0, 0, 1, 0}, 80, 80), "uid-A");
            const ModuleImage cropB = root.DeriveCrop(raw(cv::Rect(100, 0, 80, 80)).clone(),
                                                      st.DeriveChild({1, 0, -100, 0, 1, 0}, 80, 80), "uid-B");
            const ModuleImage cropARot = cropA.DeriveTransform(
                cropA.ImageObject.clone(),
                cropA.TransformState.DeriveChild({-1, 0, 79, 0, -1, 79}, 80, 80));

            FlowRelations rel;
            rel.RegisterImages({root, cropA, cropB, cropARot});

            const std::vector<ModuleImage> onlyA{cropA};
            const ChannelMatcher matcherA(onlyA, &rel);

            // 同 target_id 反向匹配：cropARot 的结果仍能绑定到 cropA
            Json entryRot = MakeLocalResult(5, &cropARot, Json::array({MakeBoxDet("ok", 1, 1, 5, 5)}));
            check(matcherA.MatchPos(entryRot) == 0, "ChannelMatcher matches bidirectional target_id");

            // 兄弟裁图隔离：cropB 的结果即便 index=0, origin_index=0 也不得匹配 cropA
            Json entryB = MakeLocalResult(0, &cropB, Json::array({MakeBoxDet("wrong", 1, 1, 5, 5)}));
            check(matcherA.IsFilteredOther(entryB, false), "sibling cropB recognized as filtered other");
            ChannelMatchOptions strictB;
            strictB.StrictId = matcherA.IsFilteredOther(entryB, false);
            check(matcherA.MatchPositions(entryB, strictB).empty(), "sibling cropB isolated from cropA");

            // 父图结果带父图 image_id 传入子图通道时，不得误绑到子图
            Json parentEntry = MakeLocalResult(0, &root, Json::array({MakeBoxDet("parent_only", 1, 1, 5, 5)}));
            check(matcherA.IsFilteredOther(parentEntry, false), "parent entry recognized as filtered other in child channel");
            const PackedFlowChannel packedParentIntoChild = PackFlowItems(onlyA, Json::array({parentEntry}), &rel, false);
            check(packedParentIntoChild.Items.size() == 1 && !packedParentIntoChild.Items[0].HasImage,
                  "parent entry with parent image_id must not bind to child crop");

            // 独立新建的外部 ModuleImage（无血缘关系、hasAnyId=false）时走历史 index/origin 回退
            const ModuleImage externalImg(raw, raw, st, 0);
            Json extEntry = MakeLocalResult(0, &externalImg, Json::array({MakeBoxDet("ext", 2, 2, 5, 5)}));
            check(!matcherA.IsFilteredOther(extEntry, false), "unrelated external image_id not filtered when hasAnyId=false");
            const PackedFlowChannel packedExternal = PackFlowItems(onlyA, Json::array({extEntry}), &rel, false);
            check(packedExternal.Items.size() == 1 && packedExternal.Items[0].HasImage &&
                  packedExternal.Items[0].Image.ImageId == cropA.ImageId,
                  "unrelated external image_id falls back cleanly when hasAnyId=false");

            // 混合通道（同时含带 image_id 与无 image_id 老模块记录）：不误伤无 ID 老记录
            Json legacyNoIdEntry = Json::object({
                {"type", "local"}, {"index", 0}, {"origin_index", 0},
                {"sample_results", Json::array({MakeBoxDet("legacy_det", 3, 3, 5, 5)})}
            });
            Json idEntryA = MakeLocalResult(0, &cropA, Json::array({MakeBoxDet("id_det", 4, 4, 5, 5)}));
            const PackedFlowChannel packedMixed = PackFlowItems(
                onlyA, Json::array({idEntryA, entryB, legacyNoIdEntry}), &rel, false);
            check(packedMixed.Items.size() == 3 &&
                  packedMixed.Items[0].HasImage && packedMixed.Items[0].Image.ImageId == cropA.ImageId &&
                  !packedMixed.Items[1].HasImage &&
                  packedMixed.Items[2].HasImage && packedMixed.Items[2].Image.ImageId == cropA.ImageId,
                  "mixed channel binds ID'd cropA + legacy no-ID entry while isolating sibling cropB");

            // 同通道双帧共享同一 target_id 时，ByTargetId 存在歧义，不得一对多误命中
            const ModuleImage cropAFlip = cropA.DeriveTransform(
                cropA.ImageObject.clone(),
                cropA.TransformState.DeriveChild({-1, 0, 79, 0, 1, 0}, 80, 80));
            rel.RegisterImage(cropAFlip);
            const std::vector<ModuleImage> dualSameTarget{cropA, cropARot};
            const ChannelMatcher matcherDual(dualSameTarget, &rel);
            Json entryFlip = MakeLocalResult(0, &cropAFlip, Json::array({MakeBoxDet("flip_det", 1, 1, 5, 5)}));
            check(!matcherDual.HasAnyIdMatch(Json::array({entryFlip})),
                  "dual frames sharing target_id must not trigger ambiguous target match");
            ChannelMatchOptions dualStrict;
            dualStrict.StrictId = true;
            check(matcherDual.MatchPositions(entryFlip, dualStrict).empty(),
                  "ambiguous ByTargetId returns empty under strict id");

            // target_id 归一化祖先链：即使子帧本身未写 parent_image_id，也能经由规范 target_id 找到父图 root
            const ModuleImage targetOnlyView(
                cropA.ImageObject.clone(), raw, cropA.TransformState, 0, "", 0, cropA.TargetId);
            rel.RegisterImage(targetOnlyView);
            const std::vector<std::int64_t> rotAncestors = rel.IterAncestorIds(targetOnlyView.ImageId);
            check(std::find(rotAncestors.begin(), rotAncestors.end(), root.ImageId) != rotAncestors.end(),
                  "IterAncestorIds resolves parent via canonical target_id");

            // unique_id 回退（无 image_id 时）
            Json uidOnly = Json::object({
                {"type", "local"}, {"index", 9}, {"origin_index", 9},
                {"unique_id", "uid-A"}, {"sample_results", Json::array()}
            });
            check(matcherA.MatchPos(uidOnly) == 0, "ChannelMatcher unique_id fallback");

            // StampChannelOutputs：老模块无 image_id 时补齐，且不对无有效 image_id 的图像写悬空 ID
            Json legacyRes = Json::array({
                Json::object({{"type", "local"}, {"index", 0}, {"origin_index", 0}, {"sample_results", Json::array()}})
            });
            rel.StampChannelOutputs(onlyA, legacyRes, false);
            check(legacyRes[0].value("image_id", static_cast<std::int64_t>(0)) == cropA.ImageId,
                  "StampChannelOutputs fills missing image_id");

            ModuleImage noIdImg = cropA;
            noIdImg.ImageId = 0;
            Json rawRes = Json::array({
                Json::object({{"type", "local"}, {"index", 0}, {"origin_index", 0}, {"sample_results", Json::array()}})
            });
            rel.StampChannelOutputs(std::vector<ModuleImage>{noIdImg}, rawRes, false);
            check(!rawRes[0].contains("image_id"), "StampChannelOutputs must not stamp dangling id for un-ID image");
        }

        // 4. FlowResultLookup：image_id -> target_id -> 祖先父图 -> 兄弟隔离 -> 惰性旧回退
        {
            const cv::Mat raw(200, 200, CV_8UC3, cv::Scalar(0, 0, 0));
            const TransformationState st(200, 200);
            const ModuleImage root(raw, raw, st, 0);
            const ModuleImage rootFlipped = root.DeriveTransform(raw.clone(), st.DeriveChild({-1, 0, 199, 0, 1, 0}, 200, 200));
            const ModuleImage cropA = root.DeriveCrop(raw(cv::Rect(0, 0, 80, 80)).clone(),
                                                      st.DeriveChild({1, 0, 0, 0, 1, 0}, 80, 80), "cropA");
            const ModuleImage subCropA = cropA.DeriveCrop(raw(cv::Rect(10, 10, 40, 40)).clone(),
                                                          cropA.TransformState.DeriveChild({1, 0, -10, 0, 1, -10}, 40, 40), "subCropA");
            const ModuleImage cropB = root.DeriveCrop(raw(cv::Rect(100, 0, 80, 80)).clone(),
                                                      st.DeriveChild({1, 0, -100, 0, 1, 0}, 80, 80), "cropB");

            FlowRelations rel;
            rel.RegisterImages({root, rootFlipped, cropA, subCropA, cropB});

            // 双向变换查找（结果在 rootFlipped 上，用 root 查询；且 subCropA 通过祖先链匹配 rootFlipped 的 target）
            const Json srcFlip = Json::array({
                MakeLocalResult(0, &rootFlipped, Json::array({MakeBoxDet("root_cls", 0, 0, 10, 10)}))
            });
            const FlowResultLookup lookupFlip(srcFlip, {rootFlipped}, &rel, true, true);
            check(lookupFlip.Top1Label(root) == "root_cls", "bidirectional target_id lookup (flipped -> root)");
            check(lookupFlip.Top1Label(subCropA) == "root_cls", "multi-hop ancestor target lookup (subCrop -> crop -> root)");

            const FlowResultLookup lookupNoParent(srcFlip, {rootFlipped}, &rel, false, true);
            check(lookupNoParent.Top1Label(subCropA).empty(), "allowParent=false blocks ancestor lookup");

            // 兄弟裁图隔离：结果在 cropA 上，cropB 必须查不到
            const Json srcCropA = Json::array({
                MakeLocalResult(0, &cropA, Json::array({MakeBoxDet("cat_A", 0, 0, 10, 10)}))
            });
            const FlowResultLookup lookupCropA(srcCropA, {cropA}, &rel, true, true);
            check(lookupCropA.Top1Label(cropA) == "cat_A", "cropA hits own label");
            check(lookupCropA.Top1Label(cropB).empty(), "sibling cropB does not hit cropA label");
        }

        // 5. ResultFilter 重排筛选 + PadPostProcess / ResultCategoryOverride / CrossModelLabelMerge / ResultLabelMerge / ReturnJson
        {
            const cv::Mat raw(120, 120, CV_8UC3, cv::Scalar(15, 25, 35));
            const TransformationState st(120, 120);
            const ModuleImage root(raw, raw, st, 3);
            const ModuleImage crop1 = root.DeriveCrop(raw(cv::Rect(0, 0, 60, 60)).clone(),
                                                      st.DeriveChild({1, 0, 0, 0, 1, 0}, 60, 60), "c1");
            const ModuleImage crop2 = root.DeriveCrop(raw(cv::Rect(60, 0, 60, 60)).clone(),
                                                      st.DeriveChild({1, 0, -60, 0, 1, 0}, 60, 60), "c2");

            ExecutionContext ctx;
            auto rel = FlowRelations::GetFromContext(&ctx);
            rel->RegisterImages({root, crop1, crop2});

            // ResultFilter 仅保留 crop2（类别 keep），确认 index 重排为 0，但 ImageId 和 origin_index=3 均不变
            auto filterFactory = ModuleRegistry::Get("post_process/result_filter");
            check(static_cast<bool>(filterFactory), "result_filter registered");
            auto filterMod = filterFactory(10, "", Json::object({{"categories", Json::array({"keep"})}}), &ctx);
            const Json inRes = Json::array({
                MakeLocalResult(0, &crop1, Json::array({MakeBoxDet("drop", 5, 5, 10, 10)})),
                MakeLocalResult(1, &crop2, Json::array({MakeBoxDet("keep", 10, 10, 20, 10)}))
            });
            const ModuleIO filtered = filterMod->Process({crop1, crop2}, inRes);
            check(filtered.ImageList.size() == 1 && filtered.ImageList[0].ImageId == crop2.ImageId &&
                  filtered.ImageList[0].OriginalIndex == 3, "ResultFilter preserves filtered image_id and OriginalIndex");
            check(filtered.ResultList.size() == 1 && filtered.ResultList[0].at("index") == 0 &&
                  filtered.ResultList[0].at("origin_index") == 3 &&
                  filtered.ResultList[0].at("image_id") == crop2.ImageId,
                  "ResultFilter preserves entry image_id and origin_index after reindex");

            // ResultCategoryOverride：分类支路按原始顺序 [crop1=cls1, crop2=cls2]，主支路为筛选后的 [crop2]
            auto overrideFactory = ModuleRegistry::Get("post_process/result_category_override");
            check(static_cast<bool>(overrideFactory), "result_category_override registered");
            auto overrideMod = overrideFactory(11, "", Json::object(), &ctx);
            overrideMod->ExtraInputsIn.emplace_back(
                std::vector<ModuleImage>{crop1, crop2},
                Json::array({
                    MakeLocalResult(0, &crop1, Json::array({MakeBoxDet("cls1", 0, 0, 10, 10)})),
                    MakeLocalResult(1, &crop2, Json::array({MakeBoxDet("cls2", 0, 0, 10, 10)}))
                }));
            const ModuleIO overridden = overrideMod->Process(filtered.ImageList, filtered.ResultList);
            check(overridden.ResultList[0].at("sample_results").at(0).at("category_name") == "cls2",
                  "ResultCategoryOverride matches crop2 by image_id after reindex");

            // CrossModelLabelMerge：只传入 crop1 的第二路标签，crop2 不得误拼 crop1 标签
            auto crossFactory = ModuleRegistry::Get("post_process/cross_model_label_merge");
            check(static_cast<bool>(crossFactory), "cross_model_label_merge registered");
            auto crossMod = crossFactory(12, "", Json::object({{"fixed_text", "_"}}), &ctx);
            crossMod->ExtraInputsIn.emplace_back(
                std::vector<ModuleImage>{crop1},
                Json::array({MakeLocalResult(0, &crop1, Json::array({MakeBoxDet("sibling_tag", 0, 0, 10, 10)}))}));
            const ModuleIO crossOut = crossMod->Process(filtered.ImageList, filtered.ResultList);
            check(crossOut.ResultList[0].at("sample_results").at(0).at("category_name") == "keep",
                  "CrossModelLabelMerge isolates sibling crop1 label from crop2");

            // ResultLabelMerge：主路为 root（整图），次路为 crop2（子图），关系表应放行并拼接父图标签
            auto labelMergeFactory = ModuleRegistry::Get("post_process/result_label_merge");
            check(static_cast<bool>(labelMergeFactory), "result_label_merge registered");
            auto labelMergeMod = labelMergeFactory(13, "", Json::object({{"fixed_text", "-"}}), &ctx);
            labelMergeMod->ExtraInputsIn.emplace_back(filtered.ImageList, filtered.ResultList);
            const ModuleIO labelMerged = labelMergeMod->Process(
                std::vector<ModuleImage>{root},
                Json::array({MakeLocalResult(0, &root, Json::array({MakeBoxDet("parent", 0, 0, 20, 20)}))}));
            check(labelMerged.ResultList[0].at("sample_results").at(0).at("category_name") == "parent-keep",
                  "ResultLabelMerge accepts parent-child related image groups");

            // ReturnJson：传入 [crop2] 图像，但 results 含 [crop1, crop2] 两条，只输出 crop2 的检测框
            auto retFactory = ModuleRegistry::Get("output/return_json");
            check(static_cast<bool>(retFactory), "return_json registered");
            auto retMod = retFactory(14, "", Json::object(), &ctx);
            retMod->Process(std::vector<ModuleImage>{crop2}, inRes);
            const auto payloads = ctx.Get<std::vector<FlowFrontendByNodePayload>>("frontend_payloads_by_node", {});
            check(payloads.size() == 1 && payloads[0].Payload.ByImage.size() == 1 &&
                  payloads[0].Payload.ByImage[0].Results.size() == 1 &&
                  payloads[0].Payload.ByImage[0].Results[0].CategoryName == "keep",
                  "ReturnJson isolates filtered sibling crop1 result from crop2");
        }

        // 6. SlidingWindow -> SlidingMerge 传递并继承父图 target_id
        {
            const cv::Mat raw(128, 128, CV_8UC3, cv::Scalar(5, 6, 7));
            const ModuleImage root(raw, raw, TransformationState(128, 128), 2);
            ExecutionContext ctx;
            auto rel = FlowRelations::GetFromContext(&ctx);
            rel->RegisterImage(root);

            auto swFactory = ModuleRegistry::Get("pre_process/sliding_window");
            auto smFactory = ModuleRegistry::Get("post_process/sliding_merge");
            check(static_cast<bool>(swFactory) && static_cast<bool>(smFactory), "sliding modules registered");
            auto sw = swFactory(20, "", Json::object({{"window_size", Json::array({64, 64})}, {"overlap", Json::array({0, 0})}}), &ctx);
            const ModuleIO tiles = sw->Process({root}, Json::array());
            check(tiles.ImageList.size() == 4, "sliding_window tile count");
            for (const auto& tile : tiles.ImageList) {
                check(tile.ParentImageId == root.ImageId && tile.TargetId == tile.ImageId,
                      "sliding_window derives crops with parent_image_id");
            }
            Json tileRes = Json::array({
                MakeLocalResult(0, &tiles.ImageList[3], Json::array({MakeBoxDet("defect", 10, 10, 20, 20)}))
            });
            auto sm = smFactory(21, "", Json::object({{"dedup_results", false}}), &ctx);
            const ModuleIO merged = sm->Process(tiles.ImageList, tileRes);
            check(merged.ImageList.size() == 1 && merged.ImageList[0].TargetId == root.TargetId &&
                  merged.ImageList[0].OriginalIndex == 2,
                  "sliding_merge restores whole image inheriting root target_id and OriginalIndex");
            check(merged.ResultList.size() == 1 &&
                  merged.ResultList[0].value("image_id", static_cast<std::int64_t>(0)) == merged.ImageList[0].ImageId &&
                  merged.ResultList[0].at("sample_results").size() == 1,
                  "sliding_merge matches tile by image_id even with stale index=0");
        }

        // 7. ImageRotateByCls 通过 image_id 匹配旋转并保持共享 target_id
        {
            const cv::Mat raw(80, 120, CV_8UC3, cv::Scalar(20, 30, 40));
            const ModuleImage img0(raw, raw, TransformationState(120, 80), 0);
            const ModuleImage img1(raw, raw, TransformationState(120, 80), 1);
            ExecutionContext ctx;
            auto rotFactory = ModuleRegistry::Get("features/image_rotate_by_cls");
            check(static_cast<bool>(rotFactory), "image_rotate_by_cls registered");
            auto rotMod = rotFactory(30, "", Json::object({{"rotate90_labels", Json::array({"rot90"})}}), &ctx);
            rotMod->ExtraInputsIn.emplace_back(
                std::vector<ModuleImage>{img1},
                Json::array({MakeLocalResult(0, &img1, Json::array({MakeBoxDet("rot90", 0, 0, 10, 10)}))}));
            const Json detIn = Json::array({
                MakeLocalResult(0, &img0, Json::array({MakeBoxDet("obj0", 10, 10, 20, 10)})),
                MakeLocalResult(1, &img1, Json::array({MakeBoxDet("obj1", 10, 10, 20, 10)}))
            });
            const ModuleIO rotated = rotMod->Process({img0, img1}, detIn);
            check(rotated.ImageList.size() == 2, "image_rotate_by_cls output image count");
            check(rotated.ImageList[0].ImageId == img0.ImageId, "unrotated img0 keeps image_id");
            check(rotated.ImageList[1].ImageId != img1.ImageId &&
                  rotated.ImageList[1].TargetId == img1.TargetId,
                  "rotated img1 derives new image_id with shared target_id");
            check(rotated.ResultList[1].at("image_id") == rotated.ImageList[1].ImageId,
                  "rotated det entry updates image_id");
        }

        // 8. FlowGraphModel 端到端验证 GraphExecutor 自动登记关系并跨分支补齐/匹配 image_id
        {
            const Json flow = Json::object({
                {"nodes", Json::array({
                    Json::object({
                        {"id", 1}, {"order", 1}, {"type", "input/frontend_image"},
                        {"outputs", Json::array({
                            Json::object({{"type", "image_chan"}, {"links", Json::array({10, 12})}}),
                            Json::object({{"type", "result_chan"}, {"links", Json::array({11})}})
                        })}
                    }),
                    Json::object({
                        {"id", 2}, {"order", 2}, {"type", "input/build_results"},
                        {"properties", Json::object({
                            {"category_name", "part"}, {"score", 0.99},
                            {"bbox_x", 20.0}, {"bbox_y", 20.0}, {"bbox_w", 60.0}, {"bbox_h", 60.0}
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
                        {"id", 3}, {"order", 3}, {"type", "features/image_generation"},
                        {"properties", Json::object({{"crop_expand", 0}, {"min_size", 1}})},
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
                        {"id", 4}, {"order", 4}, {"type", "pre_process/image_flip"},
                        {"properties", Json::object({{"direction", "水平"}})},
                        {"inputs", Json::array({Json::object({{"type", "image_chan"}, {"link", 12}})})},
                        {"outputs", Json::array({Json::object({{"type", "image_chan"}, {"links", Json::array({40})}})})}
                    }),
                    Json::object({
                        {"id", 5}, {"order", 5}, {"type", "input/build_results"},
                        {"properties", Json::object({
                            {"category_name", "board_ok"}, {"score", 0.98},
                            {"bbox_x", 0.0}, {"bbox_y", 0.0}, {"bbox_w", 100.0}, {"bbox_h", 100.0}
                        })},
                        {"inputs", Json::array({Json::object({{"type", "image_chan"}, {"link", 40}})})},
                        {"outputs", Json::array({
                            Json::object({{"type", "image_chan"}, {"links", Json::array({50})}}),
                            Json::object({{"type", "result_chan"}, {"links", Json::array({51})}})
                        })}
                    }),
                    Json::object({
                        {"id", 6}, {"order", 6}, {"type", "post_process/result_label_merge"},
                        {"properties", Json::object({{"fixed_text", ":"}})},
                        {"inputs", Json::array({
                            Json::object({{"type", "image_chan"}, {"link", 50}}),
                            Json::object({{"type", "result_chan"}, {"link", 51}}),
                            Json::object({{"type", "image_chan"}, {"link", 30}}),
                            Json::object({{"type", "result_chan"}, {"link", 31}})
                        })},
                        {"outputs", Json::array({
                            Json::object({{"type", "image_chan"}, {"links", Json::array({60})}}),
                            Json::object({{"type", "result_chan"}, {"links", Json::array({61})}})
                        })}
                    }),
                    Json::object({
                        {"id", 7}, {"order", 7}, {"type", "output/return_json"},
                        {"inputs", Json::array({
                            Json::object({{"type", "image_chan"}, {"link", 60}}),
                            Json::object({{"type", "result_chan"}, {"link", 61}})
                        })},
                        {"outputs", Json::array()}
                    })
                })}
            });

            std::string tempPath;
#ifdef _WIN32
            char tmpDirBuf[MAX_PATH] = {0};
            GetTempPathA(MAX_PATH, tmpDirBuf);
            tempPath = std::string(tmpDirBuf) + "openivs_flow_index_selftest.json";
#else
            tempPath = "/tmp/openivs_flow_index_selftest.json";
#endif
            {
                std::ofstream ofs(tempPath, std::ios::binary);
                check(static_cast<bool>(ofs), "write temp flow json");
                ofs << flow.dump(2);
            }
            struct TempCleanup {
                std::string Path;
                ~TempCleanup() { std::remove(Path.c_str()); }
            } cleanup{tempPath};

            FlowGraphModel model;
            const Json report = model.Load(tempPath, 0);
            check(report.is_object() && report.value("code", 1) == 0, "FlowGraphModel load");
            const cv::Mat inputImg(120, 120, CV_8UC3, cv::Scalar(12, 34, 56));
            const Json outArr = model.InferOneOutJson(inputImg, Json::object());
            check(outArr.is_array() && outArr.size() == 1 &&
                  outArr[0].value("category_name", std::string()) == "board_ok:part",
                  "GraphExecutor cross-branch flip+crop label merge end-to-end");
        }

        std::cout << "flow-index-selftest passed: " << checks << " assertions" << std::endl;
        return 0;
    } catch (const std::exception& ex) {
        std::cerr << ex.what() << std::endl;
        return 1;
    }
}

} // namespace dlcv_flow_index_test
