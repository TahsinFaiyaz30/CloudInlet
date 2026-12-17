// Packaged Explorer command. Runs in the COM surrogate, outside the sync engine.
#include <windows.h>
#include <shobjidl.h>
#include <shlwapi.h>
#include <wrl.h>
#include <string>
#include <memory>
#include "ShareClass.h"

using namespace Microsoft::WRL;
extern "C" IMAGE_DOS_HEADER __ImageBase;

static HRESULT ApplicationPath(std::wstring& path)
{
    path.resize(32768);
    const auto length = GetModuleFileNameW(reinterpret_cast<HMODULE>(&__ImageBase), path.data(),
        static_cast<DWORD>(path.size()));
    if (!length || length >= path.size()) return HRESULT_FROM_WIN32(GetLastError());
    path.resize(length);
    path.resize(path.find_last_of(L'\\') + 1);
    path += L"CloudInlet.exe";
    return S_OK;
}

class __declspec(uuid(CLOUDINLET_SHARE_CLSID)) ShareCommand final
    : public RuntimeClass<RuntimeClassFlags<ClassicCom>, IExplorerCommand>
{
public:
    IFACEMETHODIMP GetTitle(IShellItemArray*, PWSTR* text) override
    {
        return SHStrDupW(L"Share with CloudInlet", text);
    }

    IFACEMETHODIMP GetIcon(IShellItemArray*, PWSTR* icon) override try
    {
        *icon = nullptr;
        std::wstring path;
        const auto hr = ApplicationPath(path);
        if (FAILED(hr)) return hr;
        return SHStrDupW((path + L",0").c_str(), icon);
    }
    catch (...) { return E_OUTOFMEMORY; }

    IFACEMETHODIMP GetToolTip(IShellItemArray*, PWSTR* tip) override
    {
        return SHStrDupW(L"Choose who can open a CloudInlet link", tip);
    }

    IFACEMETHODIMP GetCanonicalName(GUID* id) override { *id = __uuidof(ShareCommand); return S_OK; }
    IFACEMETHODIMP GetFlags(EXPCMDFLAGS* flags) override { *flags = ECF_DEFAULT; return S_OK; }
    IFACEMETHODIMP EnumSubCommands(IEnumExplorerCommand** commands) override { *commands = nullptr; return E_NOTIMPL; }

    IFACEMETHODIMP GetState(IShellItemArray* items, BOOL, EXPCMDSTATE* state) override
    {
        // Do not read files or contact storage while Explorer builds its menu.
        DWORD count = 0;
        *state = items && SUCCEEDED(items->GetCount(&count)) && count > 0 && count <= 128 ? ECS_ENABLED : ECS_HIDDEN;
        return S_OK;
    }

    IFACEMETHODIMP Invoke(IShellItemArray* items, IBindCtx*) override try
    {
        DWORD count = 0;
        if (!items || FAILED(items->GetCount(&count)) || !count || count > 128) return E_INVALIDARG;
        std::wstring app;
        auto hr = ApplicationPath(app);
        if (FAILED(hr)) return hr;
        auto command = L"\"" + app + L"\" --share";
        for (DWORD index = 0; index < count; ++index)
        {
            ComPtr<IShellItem> item;
            hr = items->GetItemAt(index, &item);
            if (FAILED(hr)) return hr;
            PWSTR raw = nullptr;
            hr = item->GetDisplayName(SIGDN_FILESYSPATH, &raw);
            if (FAILED(hr)) return hr;
            std::unique_ptr<wchar_t, decltype(&CoTaskMemFree)> path(raw, CoTaskMemFree);
            // Reject virtual items, ambiguous quoting and roots. Never launch a partial selection.
            if (!raw || !*raw || wcschr(raw, L'"') || raw[wcslen(raw) - 1] == L'\\') return E_INVALIDARG;
            command.append(L" \"").append(raw).append(L"\"");
            if (command.size() >= 32767) return HRESULT_FROM_WIN32(ERROR_FILENAME_EXCED_RANGE);
        }
        STARTUPINFOW startup{};
        startup.cb = sizeof(startup);
        PROCESS_INFORMATION process{};
        const auto directory = app.substr(0, app.find_last_of(L'\\'));
        if (!CreateProcessW(app.c_str(), command.data(), nullptr, nullptr, FALSE, 0, nullptr, directory.c_str(), &startup, &process))
            return HRESULT_FROM_WIN32(GetLastError());
        CloseHandle(process.hThread);
        CloseHandle(process.hProcess);
        return S_OK;
    }
    catch (...) { return E_OUTOFMEMORY; }
};

CoCreatableClass(ShareCommand);

STDAPI DllGetClassObject(REFCLSID id, REFIID iid, void** result)
{
    return Module<InProc>::GetModule().GetClassObject(id, iid, result);
}

STDAPI DllCanUnloadNow()
{
    return Module<InProc>::GetModule().Terminate() ? S_OK : S_FALSE;
}
