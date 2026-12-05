#define UNICODE
#define _UNICODE
#include <windows.h>
#include <shellapi.h>
#include <filesystem>
#include <string>
#include <vector>
#include <cwchar>

static std::wstring QuoteArgument(const std::wstring& value)
{
    std::wstring result = L"\"";
    size_t backslashes = 0;
    for (wchar_t ch : value)
    {
        if (ch == L'\\')
        {
            ++backslashes;
        }
        else if (ch == L'"')
        {
            result.append(backslashes * 2 + 1, L'\\');
            result.push_back(L'"');
            backslashes = 0;
        }
        else
        {
            result.append(backslashes, L'\\');
            result.push_back(ch);
            backslashes = 0;
        }
    }
    result.append(backslashes * 2, L'\\');
    result.push_back(L'"');
    return result;
}

int WINAPI wWinMain(HINSTANCE, HINSTANCE, PWSTR, int)
{
    std::vector<wchar_t> modulePath(32768);
    const DWORD length = GetModuleFileNameW(nullptr, modulePath.data(), static_cast<DWORD>(modulePath.size()));
    if (length == 0 || length >= modulePath.size())
    {
        MessageBoxW(nullptr, L"アプリのインストール先を取得できません。", L"Realtime Voice Chat Translator", MB_OK | MB_ICONERROR);
        return 1;
    }

    const std::filesystem::path root = std::filesystem::path(modulePath.data()).parent_path();
    const std::filesystem::path appDirectory = root / L"App";
    const std::filesystem::path appExecutable = appDirectory / L"RealtimeVoiceChatTranslator.exe";
    if (!std::filesystem::exists(appExecutable))
    {
        MessageBoxW(nullptr, L"Appフォルダ内にアプリ本体が見つかりません。\n再度ZIPを展開してください。", L"Realtime Voice Chat Translator", MB_OK | MB_ICONERROR);
        return 1;
    }

    // App/ is both the managed application directory and the native DLL search directory.
    DWORD pathLength = GetEnvironmentVariableW(L"PATH", nullptr, 0);
    std::wstring pathValue(pathLength ? pathLength : 1, L'\0');
    if (pathLength > 1)
    {
        GetEnvironmentVariableW(L"PATH", pathValue.data(), pathLength);
        pathValue.resize(wcslen(pathValue.c_str()));
    }
    else
    {
        pathValue.clear();
    }
    std::wstring updatedPath = appDirectory.native() + L";" + pathValue;
    // Add every packaged subdirectory too: some NuGet native assets and llama.cpp
    // dependencies may be emitted below runtimes/ or llama/ rather than App/ itself.
    std::error_code directoryError;
    for (std::filesystem::recursive_directory_iterator it(appDirectory, directoryError), end;
         !directoryError && it != end; it.increment(directoryError))
    {
        if (it->is_directory(directoryError))
            updatedPath += L";" + it->path().native();
        if (directoryError)
            directoryError.clear();
    }
    SetEnvironmentVariableW(L"PATH", updatedPath.c_str());
    SetCurrentDirectoryW(appDirectory.c_str());

    int argumentCount = 0;
    LPWSTR* arguments = CommandLineToArgvW(GetCommandLineW(), &argumentCount);
    std::wstring commandLine = QuoteArgument(appExecutable.native());
    if (arguments)
    {
        for (int i = 1; i < argumentCount; ++i)
        {
            commandLine.push_back(L' ');
            commandLine += QuoteArgument(arguments[i]);
        }
        LocalFree(arguments);
    }

    STARTUPINFOW startupInfo{};
    startupInfo.cb = sizeof(startupInfo);
    PROCESS_INFORMATION processInfo{};
    std::vector<wchar_t> mutableCommand(commandLine.begin(), commandLine.end());
    mutableCommand.push_back(L'\0');
    if (!CreateProcessW(appExecutable.c_str(), mutableCommand.data(), nullptr, nullptr, FALSE,
        CREATE_UNICODE_ENVIRONMENT, nullptr, appDirectory.c_str(), &startupInfo, &processInfo))
    {
        const DWORD error = GetLastError();
        const std::wstring message = L"アプリ本体を起動できませんでした。\nエラーコード: " + std::to_wstring(error);
        MessageBoxW(nullptr, message.c_str(), L"Realtime Voice Chat Translator", MB_OK | MB_ICONERROR);
        return 1;
    }

    CloseHandle(processInfo.hThread);
    CloseHandle(processInfo.hProcess);
    return 0;
}
