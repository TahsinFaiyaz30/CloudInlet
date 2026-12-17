// This executable stands in for CloudInlet.exe inside an isolated staging folder.
// It receives a real shell selection without launching the client or sharing anything.
#include <windows.h>
#include <shlobj.h>
#include <wrl.h>
#include <filesystem>
#include <fstream>
#include "ShareClass.h"
struct __declspec(uuid(CLOUDINLET_SHARE_CLSID)) ShareClass;
using Microsoft::WRL::ComPtr;
#define CHECK(x) do { if (!(x)) return __LINE__; } while (false)

static int Verify()
{
    namespace fs = std::filesystem;
    const auto file = fs::current_path() / L"notes & data \u00e9.txt";
    const auto folder = fs::current_path() / L"Sample folder";
    const auto receipt = fs::current_path() / L"received.txt";
    if (__argc > 1)
    {
        CHECK(__argc == 4 && std::wstring(__wargv[1]) == L"--share");
        CHECK(file == __wargv[2] && folder == __wargv[3]);
        std::ofstream(receipt) << "OK";
        return 0;
    }
    fs::remove(receipt);
    fs::create_directory(folder);
    std::ofstream(file) << "test";
    ComPtr<IClassFactory> factory;
    auto module = LoadLibraryW((fs::current_path() / L"CloudInlet.Explorer.dll").c_str());
    CHECK(module);
    auto address = GetProcAddress(module, "DllGetClassObject");
    CHECK(address);
    decltype(&DllGetClassObject) getFactory;
    memcpy(&getFactory, &address, sizeof(getFactory));
    CHECK(SUCCEEDED(getFactory(__uuidof(ShareClass), IID_PPV_ARGS(&factory))));
    ComPtr<IExplorerCommand> command;
    CHECK(SUCCEEDED(factory->CreateInstance(nullptr, IID_PPV_ARGS(&command))));
    EXPCMDSTATE state{};
    CHECK(SUCCEEDED(command->GetState(nullptr, FALSE, &state)) && state == ECS_HIDDEN);
    CHECK(FAILED(command->Invoke(nullptr, nullptr)));
    PWSTR title = nullptr;
    CHECK(SUCCEEDED(command->GetTitle(nullptr, &title)) && std::wstring(title) == L"Share with CloudInlet");
    CoTaskMemFree(title);
    PIDLIST_ABSOLUTE items[] = {ILCreateFromPathW(file.c_str()), ILCreateFromPathW(folder.c_str())};
    CHECK(items[0] && items[1]);
    ComPtr<IShellItemArray> selection;
    PCIDLIST_ABSOLUTE selected[] = {items[0], items[1]};
    CHECK(SUCCEEDED(SHCreateShellItemArrayFromIDLists(2, selected, &selection)));
    for (auto item : items) ILFree(item);
    CHECK(SUCCEEDED(command->GetState(selection.Get(), FALSE, &state)) && state == ECS_ENABLED);
    CHECK(SUCCEEDED(command->Invoke(selection.Get(), nullptr)));
    for (int i = 0; i < 100 && !fs::exists(receipt); ++i) Sleep(50);
    CHECK(fs::exists(receipt));
    return 0;
}

int WINAPI wWinMain(HINSTANCE, HINSTANCE, PWSTR, int)
{
    CHECK(SUCCEEDED(CoInitializeEx(nullptr, COINIT_APARTMENTTHREADED)));
    int result = Verify();
    CoUninitialize();
    return result;
}
