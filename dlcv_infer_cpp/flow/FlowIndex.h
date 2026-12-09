#pragma once

#include <cstddef>
#include <cstdint>
#include <map>
#include <memory>
#include <string>
#include <unordered_map>
#include <unordered_set>
#include <utility>
#include <vector>

#include "flow/ExecutionContext.h"
#include "flow/FlowTypes.h"

namespace dlcv_infer {
namespace flow {

inline std::int64_t AllocateFlowImageId() {
    return ModuleImage::AllocateImageId();
}

std::int64_t ParsePositiveImageId(const Json& value);
int ParseFlowInt(const Json& value, int defaultValue = -1);
std::int64_t ParseEntryImageId(const Json& entry);
int ParseEntryIndex(const Json& entry, int defaultValue = -1);
int ParseEntryOriginIndex(const Json& entry, int defaultValue = -1);
std::string ParseEntryUniqueId(const Json& entry);
double RoundTransformNumber(double value);
std::string FormatTransformDouble(double value);
bool TryExtractAffine2x3(const Json& tf, double outAffine[6]);
std::string SerializeTransformSignature(const Json& tf);
std::string SerializeTransformSignature(const TransformationState& state);
bool HasEffectiveCrop(const Json& tf);
Json MakeLocalResult(int index,
                     const ModuleImage* wrap,
                     Json sampleResults = Json::array(),
                     const Json* transformOverride = nullptr,
                     int originIndexOverride = -1,
                     const Json* extraFields = nullptr);
std::string ExtractTop1Category(const Json& entry);
std::string MakeOriginTransformKey(int originIndex, const std::string& transformSig);

class FlowRelations;

struct ChannelMatchOptions final {
    bool StrictId = false;
    bool PreferTransform = false;
    bool TransformExclusive = false;
    bool IndexExclusive = false;
    bool FoldIndices = false;
    bool AllowOriginFallback = true;
};

/// 流程级轻量整型关系表：维护每次执行中的 image_id -> parent_image_id / target_id 关系。
class FlowRelations final {
public:
    std::unordered_map<std::int64_t, std::int64_t> ParentOf;
    std::unordered_map<std::int64_t, std::int64_t> TargetOf;

    void RegisterImage(const ModuleImage& image);
    void RegisterImages(const std::vector<ModuleImage>& images);
    std::int64_t ResolveTargetId(std::int64_t imageId) const;
    std::vector<std::int64_t> IterAncestorIds(std::int64_t imageId, std::int64_t fallbackParentId = 0) const;
    bool SharesLineageWithAny(std::int64_t imageId,
                              const std::unordered_set<std::int64_t>& otherIds) const;
    bool AreGroupsRelated(const std::vector<ModuleImage>& imagesA,
                          const std::vector<ModuleImage>& imagesB) const;
    void StampChannelOutputs(const std::vector<ModuleImage>& images, Json& results, bool syncIndex = false);

    static std::shared_ptr<FlowRelations> GetFromContext(ExecutionContext* context);
};

std::int64_t ResolveCanonicalTargetId(const FlowRelations* relations,
                                      std::int64_t imageId,
                                      const ModuleImage* wrap = nullptr);

/// 单通道图像与结果匹配器：按 image_id -> target_id -> unique_id -> 历史连法回退。
class ChannelMatcher final {
public:
    ChannelMatcher(const std::vector<ModuleImage>& wrappers, const FlowRelations* relations = nullptr);
    ChannelMatcher(const std::vector<ModuleImage>& wrappers, std::shared_ptr<const FlowRelations> relations);

    bool HasAnyIdMatch(const Json& results) const;
    bool IsFilteredOther(const Json& entry, bool anyIdMatched) const;
    std::vector<int> MatchPositions(const Json& entry,
                                    const ChannelMatchOptions& opts = ChannelMatchOptions()) const;
    int MatchPos(const Json& entry, const ChannelMatchOptions& opts = ChannelMatchOptions()) const;
    const std::vector<ModuleImage>& Wrappers() const { return WrappersRef; }

private:
    const std::vector<ModuleImage>& WrappersRef;
    std::shared_ptr<const FlowRelations> RelationsHolder;
    const FlowRelations* RelationsPtr = nullptr;

    void InitIndexes();

    std::unordered_map<std::int64_t, std::vector<int>> ByImageId;
    std::unordered_map<std::int64_t, std::vector<int>> ByTargetId;
    std::unordered_map<std::string, std::vector<int>> ByUniqueId;
    std::unordered_map<int, std::vector<int>> ByOrigin;
    std::unordered_set<std::int64_t> WrapperIds;

    mutable bool TransformCachesBuilt = false;
    mutable std::unordered_map<std::string, std::vector<int>> ByTransformSig;
    mutable std::unordered_map<std::string, std::vector<int>> ByOriginTransformSig;

    void EnsureTransformCaches() const;
};

/// 统一流程项：将单帧图像与其 local 结果记录打包为一个强关联单元。
struct FlowItem final {
    bool HasImage = false;
    ModuleImage Image;
    bool HasLocalEntry = false;
    Json Results = Json::array();
    Json Meta = Json::object();
    std::int64_t ExplicitImageId = 0;
    int EntryIndex = -1;
    bool HasExplicitOriginIndex = false;
    int ExplicitOriginIndex = -1;
    Json Transform = Json();

    std::int64_t ImageId() const {
        if (HasImage && Image.ImageId > 0) return Image.ImageId;
        return ExplicitImageId;
    }

    int OriginIndex() const {
        if (HasExplicitOriginIndex) return ExplicitOriginIndex;
        if (HasImage) return Image.OriginalIndex;
        return EntryIndex >= 0 ? EntryIndex : 0;
    }

    std::string UniqueId() const {
        const std::string metaUid = ParseEntryUniqueId(Meta);
        if (!metaUid.empty()) return metaUid;
        if (HasImage) return Image.UniqueId;
        return std::string();
    }

    FlowItem WithResults(Json newResults, const Json* metaUpdates = nullptr) const;
    Json ToEntry(int outputIndex) const;
};

struct PackedFlowChannel final {
    std::vector<FlowItem> Items;
    Json NonLocalResults = Json::array();
    std::vector<ModuleImage> InputImages;
};

PackedFlowChannel PackFlowItems(const std::vector<ModuleImage>& images,
                                const Json& results,
                                const FlowRelations* relations = nullptr,
                                bool includeUnmatchedImages = true,
                                bool foldIndices = false);

ModuleIO UnpackFlowItems(const std::vector<FlowItem>& items,
                         const PackedFlowChannel* packed = nullptr,
                         bool preserveInputImages = false,
                         FlowRelations* relations = nullptr);

/// 跨分支结果查询器：按 image_id -> 同目标 target_id -> 祖先父图 -> unique_id -> 惰性旧回退匹配。
class FlowResultLookup final {
public:
    FlowResultLookup(const Json& sourceResults,
                     const std::vector<ModuleImage>& sourceImages,
                     const FlowRelations* relations = nullptr,
                     bool allowParent = true,
                     bool allowLegacyFallback = true);

    FlowResultLookup(const Json& sourceResults,
                     const std::vector<ModuleImage>& sourceImages,
                     std::shared_ptr<const FlowRelations> relations,
                     bool allowParent = true,
                     bool allowLegacyFallback = true);

    bool Empty() const { return OrderedEntries.empty(); }
    bool HasAnyExplicitImageIds() const { return HasExplicitImageIds; }

    std::vector<const Json*> MatchEntries(const FlowItem& item, int targetIndex = -1) const;
    std::vector<const Json*> MatchEntries(const ModuleImage& image, int targetIndex = -1) const;
    std::vector<const Json*> MatchEntries(const Json& entry,
                                          const std::vector<ModuleImage>* images = nullptr,
                                          int targetIndex = -1) const;

    std::string Top1Label(const FlowItem& item, int targetIndex = -1) const;
    std::string Top1Label(const ModuleImage& image, int targetIndex = -1) const;
    std::string Top1Label(const Json& entry,
                          const std::vector<ModuleImage>* images = nullptr,
                          int targetIndex = -1) const;

private:
    std::shared_ptr<const FlowRelations> RelationsHolder;
    const FlowRelations* RelationsPtr = nullptr;
    bool AllowParent = true;
    bool AllowLegacyFallback = true;
    bool HasExplicitImageIds = false;

    void InitFromSources(const Json& sourceResults, const std::vector<ModuleImage>& sourceImages);

    std::vector<Json> OrderedEntries;
    std::unordered_map<std::int64_t, std::vector<size_t>> ByImageId;
    std::unordered_map<std::int64_t, std::vector<size_t>> ByTargetId;
    std::unordered_map<std::string, std::vector<size_t>> ByUniqueId;

    mutable bool LegacyBuilt = false;
    mutable bool HasSourceTransform = false;
    mutable std::unordered_map<int, std::vector<size_t>> ByIndex;
    mutable std::unordered_map<int, std::vector<size_t>> ByOrigin;
    mutable std::unordered_map<int, int> OriginCounts;
    mutable std::unordered_map<int, bool> OriginHasCrop;
    mutable std::unordered_map<std::string, std::vector<size_t>> ByOriginTransform;
    mutable std::unordered_set<std::string> AmbiguousOriginTransforms;
    mutable std::unordered_map<std::string, std::vector<size_t>> ByTransform;
    mutable std::unordered_set<std::string> AmbiguousTransforms;

    mutable std::map<std::pair<const void*, size_t>, std::unordered_map<std::int64_t, const ModuleImage*>> QueryImageMaps;

    const ModuleImage* ResolveQueryImage(std::int64_t explicitEid,
                                         int idx,
                                         const std::vector<ModuleImage>* images) const;
    void EnsureLegacyIndexes() const;
    std::vector<const Json*> CollectByIndices(const std::vector<size_t>& indices) const;
    std::vector<const Json*> MatchByKeys(std::int64_t imageId,
                                         std::int64_t targetId,
                                         std::int64_t parentId,
                                         const std::string& uid,
                                         int idx,
                                         int oidx,
                                         bool effectiveExplicitId,
                                         const Json* rawTransform,
                                         const ModuleImage* wrap) const;
    static std::string PickTop1FromMatches(const std::vector<const Json*>& matches);
};

} // namespace flow
} // namespace dlcv_infer
