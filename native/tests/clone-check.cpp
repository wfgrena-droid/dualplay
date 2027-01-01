#include "../display.cpp"
#include <cstdio>
#include <filesystem>
#include <fstream>

namespace {
bool save(const std::filesystem::path& path, const Layout& layout) {
    std::ofstream out(path, std::ios::binary | std::ios::trunc);
    const UINT lengths[]{static_cast<UINT>(layout.paths.size()), static_cast<UINT>(layout.modes.size())};
    out.write(reinterpret_cast<const char*>(lengths), sizeof(lengths));
    out.write(reinterpret_cast<const char*>(layout.paths.data()), lengths[0] * sizeof(DISPLAYCONFIG_PATH_INFO));
    out.write(reinterpret_cast<const char*>(layout.modes.data()), lengths[1] * sizeof(DISPLAYCONFIG_MODE_INFO));
    out.flush();
    return static_cast<bool>(out);
}

bool load(const std::filesystem::path& path, Layout& layout) {
    std::ifstream in(path, std::ios::binary);
    UINT lengths[2]{};
    in.read(reinterpret_cast<char*>(lengths), sizeof(lengths));
    if (!in || lengths[0] != 2 || lengths[1] > 64 || lengths[1] < 2) return false;
    layout.paths.resize(lengths[0]);
    layout.modes.resize(lengths[1]);
    in.read(reinterpret_cast<char*>(layout.paths.data()), lengths[0] * sizeof(DISPLAYCONFIG_PATH_INFO));
    in.read(reinterpret_cast<char*>(layout.modes.data()), lengths[1] * sizeof(DISPLAYCONFIG_MODE_INFO));
    return static_cast<bool>(in) && in.peek() == EOF;
}

LONG cloneFrom(Layout& copy, size_t index) {
    auto& mirror = copy.paths[1 - index];
    const auto& base = copy.paths[index];
    if (!sameAdapter(base.sourceInfo.adapterId, mirror.sourceInfo.adapterId)) return ERROR_NOT_SUPPORTED;
    mirror.sourceInfo.id = base.sourceInfo.id;
    mirror.sourceInfo.modeInfoIdx = base.sourceInfo.modeInfoIdx;
    mirror.targetInfo.scaling = DISPLAYCONFIG_SCALING_ASPECTRATIOCENTEREDMAX;
    return setExact(copy, SDC_VALIDATE);
}

void print(const wchar_t* phase, const Layout& layout) {
    for (const auto& path : layout.paths) {
        const auto info = describe(path, layout);
        const auto* signal = path.targetInfo.modeInfoIdx < layout.modes.size()
            ? &layout.modes[path.targetInfo.modeInfoIdx].targetMode.targetVideoSignalInfo : nullptr;
        wprintf(L"%ls,%ls,%d,%d,%.4f,%u,%u,%u\n", phase, info.name, info.width, info.height, info.hz,
            signal ? signal->activeSize.cx : 0, signal ? signal->activeSize.cy : 0,
            static_cast<unsigned>(path.targetInfo.scaling));
    }
}
}

int wmain(int argc, wchar_t** argv) {
    Layout original;
    if (argc == 4 && wcscmp(argv[1], L"--watchdog") == 0) {
        if (!load(argv[2], original)) return 3;
        const HANDLE ready = OpenEventW(EVENT_MODIFY_STATE, FALSE, argv[3]);
        if (!ready) return 4;
        SetEvent(ready);
        CloseHandle(ready);
        Sleep(15000);
        for (int attempt = 0; attempt < 6; ++attempt) {
            Layout actual;
            if (query(QDC_ONLY_ACTIVE_PATHS, actual) == ERROR_SUCCESS && samePlacement(original, actual)) return 0;
            if (setExact(original, SDC_APPLY) == ERROR_SUCCESS &&
                query(QDC_ONLY_ACTIVE_PATHS, actual) == ERROR_SUCCESS && samePlacement(original, actual)) {
                print(L"restored", actual);
                return 0;
            }
            Sleep(750);
        }
        return 5;
    }
    const LONG read = query(QDC_ONLY_ACTIVE_PATHS, original);
    if (read != ERROR_SUCCESS) { wprintf(L"CCD error,%ld\n", read); return 2; }
    print(L"original", original);
    if (original.paths.size() != 2) {
        wprintf(L"clone-validation-skipped,active-paths,%zu\n", original.paths.size());
        return argc == 1 ? 0 : 2;
    }
    for (size_t side = 0; side < 2; ++side) {
        auto check = original;
        const auto result = cloneFrom(check, side);
        wprintf(L"validation,%ls,%ld\n", describe(original.paths[side], original).name, result);
    }
    if (argc == 1) return 0;
    if (argc != 4 || wcscmp(argv[1], L"--approved-15-second-clone") != 0 ||
        (wcscmp(argv[2], L"0") != 0 && wcscmp(argv[2], L"1") != 0)) return 6;
    auto clone = original;
    if (cloneFrom(clone, argv[2][0] - L'0') != ERROR_SUCCESS || !save(argv[3], original)) return 7;
    const auto name = L"Local\\DualPlay.CloneQA." + std::to_wstring(GetCurrentProcessId());
    const HANDLE ready = CreateEventW(nullptr, TRUE, FALSE, name.c_str());
    if (!ready) return 8;
    wchar_t exe[MAX_PATH]{};
    GetModuleFileNameW(nullptr, exe, ARRAYSIZE(exe));
    std::wstring invocation = std::wstring(L"\"") + exe + L"\" --watchdog \"" +
        std::filesystem::absolute(argv[3]).wstring() + L"\" \"" + name + L"\"";
    STARTUPINFOW startup{sizeof(startup)};
    PROCESS_INFORMATION process{};
    if (!CreateProcessW(exe, invocation.data(), nullptr, nullptr, TRUE, 0, nullptr, nullptr, &startup, &process)) {
        CloseHandle(ready);
        return 9;
    }
    CloseHandle(process.hThread);
    const bool armed = WaitForSingleObject(ready, 2500) == WAIT_OBJECT_0;
    CloseHandle(ready);
    if (!armed) { CloseHandle(process.hProcess); return 10; }
    const auto result = setExact(clone, SDC_APPLY);
    wprintf(L"apply,%ld\n", result);
    Layout live;
    if (query(QDC_ONLY_ACTIVE_PATHS, live) == ERROR_SUCCESS) print(L"live", live);
    WaitForSingleObject(process.hProcess, 23000);
    DWORD code{};
    GetExitCodeProcess(process.hProcess, &code);
    CloseHandle(process.hProcess);
    return result == ERROR_SUCCESS && code == 0 ? 0 : 11;
}
