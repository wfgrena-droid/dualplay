#include <windows.h>
#include <vector>
#include <array>
#include <string>
#include <algorithm>
#include <map>
#include <cstdint>

#define API extern "C" __declspec(dllexport)

namespace {
struct Layout {
    std::vector<DISPLAYCONFIG_PATH_INFO> paths;
    std::vector<DISPLAYCONFIG_MODE_INFO> modes;
};

LONG query(UINT flags, Layout& layout) {
    flags |= QDC_VIRTUAL_REFRESH_RATE_AWARE;
    for (int attempt = 0; attempt < 4; ++attempt) {
        UINT paths{}, modes{};
        auto code = GetDisplayConfigBufferSizes(flags, &paths, &modes);
        if (code != ERROR_SUCCESS) return code;
        layout.paths.resize(paths);
        layout.modes.resize(modes);
        code = QueryDisplayConfig(flags, &paths, layout.paths.data(), &modes, layout.modes.data(), nullptr);
        if (code == ERROR_INSUFFICIENT_BUFFER) continue;
        layout.paths.resize(paths);
        layout.modes.resize(modes);
        return code;
    }
    return ERROR_INSUFFICIENT_BUFFER;
}

DISPLAYCONFIG_TARGET_DEVICE_NAME targetName(const DISPLAYCONFIG_PATH_INFO& path) {
    DISPLAYCONFIG_TARGET_DEVICE_NAME info{};
    info.header = { DISPLAYCONFIG_DEVICE_INFO_GET_TARGET_NAME, sizeof(info), path.targetInfo.adapterId, path.targetInfo.id };
    DisplayConfigGetDeviceInfo(&info.header);
    return info;
}

bool sameAdapter(LUID a, LUID b) {
    return a.HighPart == b.HighPart && a.LowPart == b.LowPart;
}

bool sameTarget(const DISPLAYCONFIG_PATH_INFO& a, const DISPLAYCONFIG_PATH_INFO& b) {
    return a.targetInfo.id == b.targetInfo.id && sameAdapter(a.targetInfo.adapterId, b.targetInfo.adapterId);
}

bool sameSource(const DISPLAYCONFIG_PATH_INFO& a, const DISPLAYCONFIG_PATH_INFO& b) {
    return a.sourceInfo.id == b.sourceInfo.id && sameAdapter(a.sourceInfo.adapterId, b.sourceInfo.adapterId);
}

struct DisplayInfo {
    wchar_t id[128], name[64], device[32];
    int active, available, x, y, width, height, primary, technology;
    double hz;
};

std::wstring hardwareId(const DISPLAYCONFIG_PATH_INFO& path, const DISPLAYCONFIG_TARGET_DEVICE_NAME& name) {
    if (*name.monitorDevicePath) return name.monitorDevicePath;
    return L"target:" + std::to_wstring(path.targetInfo.adapterId.HighPart) + L":" +
        std::to_wstring(path.targetInfo.adapterId.LowPart) + L":" + std::to_wstring(path.targetInfo.id);
}

DisplayInfo describe(const DISPLAYCONFIG_PATH_INFO& path, const Layout& active) {
    DisplayInfo result{};
    auto name = targetName(path);
    auto id = hardwareId(path, name);
    wcsncpy_s(result.id, id.c_str(), _TRUNCATE);
    wcsncpy_s(result.name, name.monitorFriendlyDeviceName, _TRUNCATE);
    result.technology = static_cast<int>(path.targetInfo.outputTechnology);
    result.available = path.targetInfo.targetAvailable != FALSE;
    result.active = (path.flags & DISPLAYCONFIG_PATH_ACTIVE) != 0;

    if (!result.active) return result;
    DISPLAYCONFIG_SOURCE_DEVICE_NAME source{};
    source.header = { DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME, sizeof(source), path.sourceInfo.adapterId, path.sourceInfo.id };
    if (DisplayConfigGetDeviceInfo(&source.header) == ERROR_SUCCESS)
        wcsncpy_s(result.device, source.viewGdiDeviceName, _TRUNCATE);

    if (path.sourceInfo.modeInfoIdx < active.modes.size()) {
        const auto& mode = active.modes[path.sourceInfo.modeInfoIdx].sourceMode;
        result.x = mode.position.x;
        result.y = mode.position.y;
        result.width = static_cast<int>(mode.width);
        result.height = static_cast<int>(mode.height);
        result.primary = result.x == 0 && result.y == 0;
    }
    auto rate = path.targetInfo.refreshRate;
    if (rate.Denominator) result.hz = static_cast<double>(rate.Numerator) / rate.Denominator;
    return result;
}

LONG setExact(Layout& layout, UINT action) {
    if (layout.paths.empty()) return ERROR_INVALID_PARAMETER;
    return SetDisplayConfig(static_cast<UINT>(layout.paths.size()), layout.paths.data(),
        static_cast<UINT>(layout.modes.size()), layout.modes.data(),
        SDC_USE_SUPPLIED_DISPLAY_CONFIG | SDC_VIRTUAL_REFRESH_RATE_AWARE | action);
}

Layout original;
struct RememberedMode {
    DISPLAYCONFIG_MODE_INFO source;
    DISPLAYCONFIG_MODE_INFO target;
    DISPLAYCONFIG_PATH_INFO path;
};
std::map<std::wstring, RememberedMode> remembered;
void remember(const Layout& active) {
    for (const auto& path : active.paths) {
        if (path.sourceInfo.modeInfoIdx >= active.modes.size() || path.targetInfo.modeInfoIdx >= active.modes.size())
            continue;
        remembered[hardwareId(path, targetName(path))] = {
            active.modes[path.sourceInfo.modeInfoIdx], active.modes[path.targetInfo.modeInfoIdx], path
        };
    }
}

const DISPLAYCONFIG_PATH_INFO* select(const Layout& all, const std::wstring& id,
    const DISPLAYCONFIG_PATH_INFO* reserved) {
    const DISPLAYCONFIG_PATH_INFO* inactive{};
    for (const auto& path : all.paths) {
        if (!path.targetInfo.targetAvailable || (reserved && sameSource(path, *reserved))) continue;
        if (hardwareId(path, targetName(path)) != id) continue;
        if (path.flags & DISPLAYCONFIG_PATH_ACTIVE) return &path;
        if (!inactive) inactive = &path;
    }
    return inactive;
}

void appendRemembered(Layout& next, DISPLAYCONFIG_PATH_INFO path, const std::wstring& id,
    LONG x, bool& allModes) {
    const auto found = remembered.find(id);
    path.flags = DISPLAYCONFIG_PATH_ACTIVE;
    path.sourceInfo.modeInfoIdx = DISPLAYCONFIG_PATH_MODE_IDX_INVALID;
    path.targetInfo.modeInfoIdx = DISPLAYCONFIG_PATH_MODE_IDX_INVALID;
    if (found != remembered.end()) {
        const auto& saved = found->second;
        path.flags |= saved.path.flags & DISPLAYCONFIG_PATH_BOOST_REFRESH_RATE;
        auto source = saved.source;
        source.adapterId = path.sourceInfo.adapterId;
        source.id = path.sourceInfo.id;
        source.sourceMode.position = {x, 0};
        auto target = saved.target;
        target.adapterId = path.targetInfo.adapterId;
        target.id = path.targetInfo.id;
        path.targetInfo.rotation = saved.path.targetInfo.rotation;
        path.targetInfo.scaling = saved.path.targetInfo.scaling;
        path.targetInfo.refreshRate = saved.path.targetInfo.refreshRate;
        path.targetInfo.scanLineOrdering = saved.path.targetInfo.scanLineOrdering;
        path.sourceInfo.modeInfoIdx = static_cast<UINT>(next.modes.size());
        next.modes.push_back(source);
        path.targetInfo.modeInfoIdx = static_cast<UINT>(next.modes.size());
        next.modes.push_back(target);
    } else {
        allModes = false;
    }
    next.paths.push_back(path);
}

bool verifyMode(const Layout& actual, const std::wstring& main, const std::wstring& viewer) {
    if (actual.paths.size() != (viewer.empty() ? 1u : 2u)) return false;
    for (const auto& path : actual.paths) {
        auto info = describe(path, actual);
        if ((info.primary && main != info.id) || (!info.primary && viewer != info.id)) return false;
        auto known = remembered.find(info.id);
        if (known == remembered.end()) continue;
        const auto& saved = known->second;
        auto rate = saved.path.targetInfo.refreshRate;
        const double hz = rate.Denominator ? static_cast<double>(rate.Numerator) / rate.Denominator : 0;
        if (info.width != static_cast<int>(saved.source.sourceMode.width) ||
            info.height != static_cast<int>(saved.source.sourceMode.height) ||
            (hz > 0 && (hz - info.hz > 0.1 || info.hz - hz > 0.1))) return false;
        if (path.targetInfo.modeInfoIdx >= actual.modes.size() ||
            (path.flags & DISPLAYCONFIG_PATH_BOOST_REFRESH_RATE) != (saved.path.flags & DISPLAYCONFIG_PATH_BOOST_REFRESH_RATE))
            return false;
        const auto& actualSignal = actual.modes[path.targetInfo.modeInfoIdx].targetMode.targetVideoSignalInfo;
        const auto& savedSignal = saved.target.targetMode.targetVideoSignalInfo;
        if (actualSignal.activeSize.cx != savedSignal.activeSize.cx || actualSignal.activeSize.cy != savedSignal.activeSize.cy ||
            actualSignal.pixelRate != savedSignal.pixelRate || actualSignal.scanLineOrdering != savedSignal.scanLineOrdering)
            return false;
    }
    return true;
}

bool samePlacement(const Layout& first, const Layout& second) {
    if (first.paths.size() != second.paths.size()) return false;
    for (const auto& path : first.paths) {
        const auto candidate = std::find_if(second.paths.begin(), second.paths.end(),
            [&path](const auto& other) { return sameTarget(path, other); });
        if (candidate == second.paths.end()) return false;
        const auto left = describe(path, first);
        const auto right = describe(*candidate, second);
        if (left.x != right.x || left.y != right.y || left.width != right.width ||
            left.height != right.height || left.hz != right.hz) return false;
    }
    return true;
}
}

API int dp_displays(DisplayInfo* output, int capacity) {
    Layout active, all;
    auto status = query(QDC_ONLY_ACTIVE_PATHS, active);
    if (status != ERROR_SUCCESS) return -status;
    if (query(QDC_ALL_PATHS, all) != ERROR_SUCCESS) all = active;
    remember(active);
    std::vector<DISPLAYCONFIG_PATH_INFO> paths = active.paths;
    for (const auto& path : all.paths) {
        if (path.targetInfo.targetAvailable && std::none_of(paths.begin(), paths.end(),
            [&path](const auto& existing) { return sameTarget(existing, path); }))
            paths.push_back(path);
    }
    int count = 0;
    for (const auto& path : paths) {
        if (count >= capacity) break;
        output[count++] = describe(path, active);
    }
    return count;
}

API int dp_display_color(const wchar_t* id, int* mode, int* bits, int* encoding) {
    Layout active;
    if (query(QDC_ONLY_ACTIVE_PATHS, active) != ERROR_SUCCESS) return 0;
    for (const auto& path : active.paths) {
        if (hardwareId(path, targetName(path)) != id) continue;
        DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO_2 color{};
        color.header = { DISPLAYCONFIG_DEVICE_INFO_GET_ADVANCED_COLOR_INFO_2, sizeof(color),
            path.targetInfo.adapterId, path.targetInfo.id };
        if (DisplayConfigGetDeviceInfo(&color.header) != ERROR_SUCCESS) return 0;
        *mode = color.activeColorMode;
        *bits = color.bitsPerColorChannel;
        *encoding = color.colorEncoding;
        return 1;
    }
    return 0;
}

API int dp_apply_displays(const wchar_t* primary, const wchar_t* second) {
    const std::wstring main(primary), viewer(second);
    if (main.empty() || main == viewer) return ERROR_INVALID_PARAMETER;
    Layout before, all, next;
    LONG code = query(QDC_ONLY_ACTIVE_PATHS, before);
    if (code != ERROR_SUCCESS || before.paths.empty()) return code ? code : ERROR_NOT_FOUND;
    code = query(QDC_ALL_PATHS, all);
    if (code != ERROR_SUCCESS) return code;
    remember(before);
    if (verifyMode(before, main, viewer)) return 0;
    auto first = select(all, main, nullptr);
    if (!first) return ERROR_NOT_FOUND;
    const DISPLAYCONFIG_PATH_INFO* other{};
    if (!viewer.empty()) {
        other = select(all, viewer, first);
        if (!other) {
            other = select(all, viewer, nullptr);
            if (other) first = select(all, main, other);
        }
        if (!first || !other) return ERROR_NOT_SUPPORTED;
    }
    bool exact = true;
    appendRemembered(next, *first, main, 0, exact);
    if (other) {
        const auto found = remembered.find(main);
        const auto width = found == remembered.end() ? 0L : static_cast<LONG>(found->second.source.sourceMode.width);
        appendRemembered(next, *other, viewer, width, exact);
    }
    // Unknown timings must be negotiated by Windows outside DualPlay.
    if (!exact) return ERROR_NOT_SUPPORTED;
    code = setExact(next, SDC_VALIDATE);
    if (code != ERROR_SUCCESS) return code;
    code = setExact(next, SDC_APPLY);
    Layout actual;
    const auto read = query(QDC_ONLY_ACTIVE_PATHS, actual);
    if (code != ERROR_SUCCESS && read == ERROR_SUCCESS && samePlacement(before, actual)) return code;
    if (code != ERROR_SUCCESS || read != ERROR_SUCCESS || !verifyMode(actual, main, viewer)) {
        auto recovery = setExact(before, SDC_APPLY);
        if (recovery != ERROR_SUCCESS) {
            // A hot-unplug can invalidate both layouts. Do not select new signal modes.
            return recovery;
        }
        return code ? code : ERROR_INVALID_STATE;
    }
    if (original.paths.empty()) original = std::move(before);
    POINT cursor{};
    if (GetCursorPos(&cursor)) {
        auto mainInfo = describe(*std::find_if(actual.paths.begin(), actual.paths.end(),
            [&actual](const auto& path) { return describe(path, actual).primary != 0; }), actual);
        RECT bounds{0, 0, mainInfo.width, mainInfo.height};
        if (!PtInRect(&bounds, cursor)) SetCursorPos(mainInfo.width / 2, mainInfo.height / 2);
    }
    return 0;
}

API int dp_restore_displays() {
    if (original.paths.empty()) return 0;
    Layout live;
    auto status = query(QDC_ONLY_ACTIVE_PATHS, live);
    if (status != ERROR_SUCCESS) return status;
    remember(live);
    Layout restored = original;
    for (auto& path : restored.paths) {
        const auto id = hardwareId(path, targetName(path));
        const auto known = remembered.find(id);
        if (known == remembered.end() || path.sourceInfo.modeInfoIdx >= restored.modes.size() ||
            path.targetInfo.modeInfoIdx >= restored.modes.size())
            return ERROR_NOT_SUPPORTED;

        auto& source = restored.modes[path.sourceInfo.modeInfoIdx].sourceMode;
        const POINTL position = source.position;
        source = known->second.source.sourceMode;
        source.position = position;
        restored.modes[path.targetInfo.modeInfoIdx].targetMode = known->second.target.targetMode;
        const auto& timing = known->second.path;
        path.targetInfo.refreshRate = timing.targetInfo.refreshRate;
        path.targetInfo.rotation = timing.targetInfo.rotation;
        path.targetInfo.scaling = timing.targetInfo.scaling;
        path.targetInfo.scanLineOrdering = timing.targetInfo.scanLineOrdering;
        path.flags = (path.flags & ~DISPLAYCONFIG_PATH_BOOST_REFRESH_RATE) |
            (timing.flags & DISPLAYCONFIG_PATH_BOOST_REFRESH_RATE);
    }
    if (samePlacement(restored, live)) { original = {}; return 0; }
    status = setExact(restored, SDC_VALIDATE);
    if (status == ERROR_SUCCESS) status = setExact(restored, SDC_APPLY);
    if (status == ERROR_SUCCESS) original = {};
    return status;
}

#ifdef DP_EXPERIMENT
API LONG dp_validate_clone(int primaryIndex) {
    Layout active;
    const auto result = query(QDC_ONLY_ACTIVE_PATHS, active);
    if (result != ERROR_SUCCESS) return result;
    if (active.paths.size() != 2 || primaryIndex < 0 || primaryIndex >= 2) return ERROR_INVALID_PARAMETER;
    const auto& base = active.paths[primaryIndex];
    auto& mirror = active.paths[1 - primaryIndex];
    if (!sameAdapter(base.sourceInfo.adapterId, mirror.sourceInfo.adapterId)) return ERROR_NOT_SUPPORTED;
    mirror.sourceInfo.id = base.sourceInfo.id;
    mirror.sourceInfo.modeInfoIdx = base.sourceInfo.modeInfoIdx;
    mirror.targetInfo.scaling = DISPLAYCONFIG_SCALING_ASPECTRATIOCENTEREDMAX;
    return setExact(active, SDC_VALIDATE);
}
#endif
