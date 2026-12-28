// VPrintMon.cpp - user-mode print port monitor for the VPrint Router virtual printer.
//
// The inbox v3 XPS rendering driver (Microsoft enhanced Point and Print
// compatibility driver) writes the finished XPS job into this port monitor.
// The monitor stores the captured job plus a small JSON descriptor in the
// shared queue directory, where VPrintRouter.exe picks it up.

#include <windows.h>
#include <winspool.h>
#include <winsplp.h>
#include <strsafe.h>

#include <cstdarg>
#include <cstdio>
#include <new>
#include <string>

namespace {

constexpr wchar_t kPortName[] = L"VPRINTER:";
constexpr wchar_t kMonitorName[] = L"VPrint Router Monitor";
constexpr wchar_t kPortDescription[] = L"VPrint Router virtual port";
constexpr wchar_t kDefaultSpoolDir[] = L"C:\\ProgramData\\VPrintRouter\\Queue";
constexpr wchar_t kDefaultLogDir[] = L"C:\\ProgramData\\VPrintRouter\\logs";
constexpr wchar_t kRegKey[] = L"SOFTWARE\\VPrintRouter";
constexpr DWORD kPortMagic = 0x56505254;       // 'VPRT'
constexpr ULONG_PTR kMonitorHandle = 0x5650524D; // 'VPRM'

LONG g_jobSequence = 0;
MONITOR2 g_monitor = {};

std::wstring UtcStamp(bool compact)
{
    SYSTEMTIME st = {};
    ::GetSystemTime(&st);
    wchar_t buffer[64] = {};
    if (compact) {
        ::StringCchPrintfW(buffer, _countof(buffer), L"%04u%02u%02uT%02u%02u%02u_%03uZ",
            st.wYear, st.wMonth, st.wDay, st.wHour, st.wMinute, st.wSecond, st.wMilliseconds);
    } else {
        ::StringCchPrintfW(buffer, _countof(buffer), L"%04u-%02u-%02uT%02u:%02u:%02u.%03uZ",
            st.wYear, st.wMonth, st.wDay, st.wHour, st.wMinute, st.wSecond, st.wMilliseconds);
    }
    return buffer;
}

void LogLine(const wchar_t* format, ...)
{
    ::CreateDirectoryW(L"C:\\ProgramData\\VPrintRouter", nullptr);
    ::CreateDirectoryW(kDefaultLogDir, nullptr);

    wchar_t message[2048] = {};
    va_list args;
    va_start(args, format);
    ::StringCchVPrintfW(message, _countof(message), format, args);
    va_end(args);

    const std::wstring line = UtcStamp(false) + L" [VPrintMon] " + message + L"\r\n";

    HANDLE file = ::CreateFileW(
        L"C:\\ProgramData\\VPrintRouter\\logs\\monitor.log",
        FILE_APPEND_DATA,
        FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
        nullptr,
        OPEN_ALWAYS,
        FILE_ATTRIBUTE_NORMAL,
        nullptr);
    if (file == INVALID_HANDLE_VALUE) {
        return;
    }

    const int bytesNeeded = ::WideCharToMultiByte(CP_UTF8, 0, line.c_str(), static_cast<int>(line.size()),
        nullptr, 0, nullptr, nullptr);
    if (bytesNeeded > 0) {
        std::string utf8(static_cast<size_t>(bytesNeeded), '\0');
        ::WideCharToMultiByte(CP_UTF8, 0, line.c_str(), static_cast<int>(line.size()),
            &utf8[0], bytesNeeded, nullptr, nullptr);
        DWORD written = 0;
        ::WriteFile(file, utf8.data(), static_cast<DWORD>(utf8.size()), &written, nullptr);
    }
    ::CloseHandle(file);
}

std::wstring GetSpoolDirectory()
{
    wchar_t buffer[1024] = {};
    DWORD size = sizeof(buffer);
    const LSTATUS status = ::RegGetValueW(
        HKEY_LOCAL_MACHINE,
        kRegKey,
        L"SpoolDirectory",
        RRF_RT_REG_SZ | RRF_RT_REG_EXPAND_SZ,
        nullptr,
        buffer,
        &size);
    if (status == ERROR_SUCCESS && buffer[0] != L'\0') {
        return buffer;
    }
    return kDefaultSpoolDir;
}

std::wstring JoinPath(const std::wstring& directory, const std::wstring& child)
{
    if (!directory.empty() && (directory.back() == L'\\' || directory.back() == L'/')) {
        return directory + child;
    }
    return directory + L"\\" + child;
}

std::string JsonEscape(const std::wstring& value)
{
    std::wstring escaped;
    escaped.reserve(value.size() + 8);
    for (const wchar_t ch : value) {
        switch (ch) {
        case L'"': escaped += L"\\\""; break;
        case L'\\': escaped += L"\\\\"; break;
        case L'\b': escaped += L"\\b"; break;
        case L'\f': escaped += L"\\f"; break;
        case L'\n': escaped += L"\\n"; break;
        case L'\r': escaped += L"\\r"; break;
        case L'\t': escaped += L"\\t"; break;
        default:
            if (ch < 0x20) {
                wchar_t tmp[8] = {};
                ::StringCchPrintfW(tmp, _countof(tmp), L"\\u%04x", static_cast<unsigned>(ch));
                escaped += tmp;
            } else {
                escaped.push_back(ch);
            }
            break;
        }
    }

    if (escaped.empty()) {
        return {};
    }

    const int needed = ::WideCharToMultiByte(CP_UTF8, 0, escaped.c_str(), static_cast<int>(escaped.size()),
        nullptr, 0, nullptr, nullptr);
    if (needed <= 0) {
        return {};
    }
    std::string utf8(static_cast<size_t>(needed), '\0');
    ::WideCharToMultiByte(CP_UTF8, 0, escaped.c_str(), static_cast<int>(escaped.size()),
        &utf8[0], needed, nullptr, nullptr);
    return utf8;
}

bool WriteUtf8File(const std::wstring& path, const std::string& data)
{
    HANDLE file = ::CreateFileW(path.c_str(), GENERIC_WRITE, 0, nullptr, CREATE_ALWAYS,
        FILE_ATTRIBUTE_NORMAL, nullptr);
    if (file == INVALID_HANDLE_VALUE) {
        return false;
    }

    DWORD written = 0;
    bool ok = data.empty() ||
        (::WriteFile(file, data.data(), static_cast<DWORD>(data.size()), &written, nullptr) &&
         written == data.size());
    if (ok) {
        ok = ::FlushFileBuffers(file) != FALSE;
    }
    ::CloseHandle(file);
    if (!ok) {
        ::DeleteFileW(path.c_str());
    }
    return ok;
}

bool WriteMetadata(const std::wstring& metaPath, DWORD jobId, const std::wstring& documentName,
    const std::wstring& printerName)
{
    const std::string created = JsonEscape(UtcStamp(false));
    std::string json;
    json.reserve(256 + documentName.size() * 2 + printerName.size() * 2);
    json += "{\"jobId\":";
    json += std::to_string(jobId);
    json += ",\"documentName\":\"";
    json += JsonEscape(documentName);
    json += "\",\"printerName\":\"";
    json += JsonEscape(printerName);
    json += "\",\"createdUtc\":\"";
    json += created;
    json += "\"}\n";
    return WriteUtf8File(metaPath, json);
}

struct PortHandle
{
    DWORD magic = 0;
    CRITICAL_SECTION cs = {};
    bool csInitialized = false;
    bool started = false;
    bool failed = false;
    DWORD lastError = 0;
    HANDLE file = INVALID_HANDLE_VALUE;
    std::wstring basePath;
    std::wstring partPath;
    std::wstring metaPath;
    std::wstring jobPath;
    DWORD jobId = 0;
    std::wstring documentName;
    std::wstring printerName;
    unsigned long long bytesWritten = 0;
};

bool IsValidHandle(HANDLE handle)
{
    return handle != nullptr && reinterpret_cast<PortHandle*>(handle)->magic == kPortMagic;
}

void ClearJobLocked(PortHandle* port, bool deleteFiles)
{
    if (port->file != INVALID_HANDLE_VALUE) {
        ::CloseHandle(port->file);
        port->file = INVALID_HANDLE_VALUE;
    }
    if (deleteFiles) {
        if (!port->partPath.empty()) {
            ::DeleteFileW(port->partPath.c_str());
        }
        if (!port->metaPath.empty()) {
            ::DeleteFileW(port->metaPath.c_str());
        }
    }
    port->basePath.clear();
    port->partPath.clear();
    port->metaPath.clear();
    port->jobPath.clear();
    port->jobId = 0;
    port->documentName.clear();
    port->printerName.clear();
    port->bytesWritten = 0;
    port->started = false;
    port->failed = false;
    port->lastError = 0;
}

void ResetJobLocked(PortHandle* port)
{
    ClearJobLocked(port, true);
}

PortHandle* CreatePortHandle()
{
    auto* port = new (std::nothrow) PortHandle();
    if (port == nullptr) {
        return nullptr;
    }
    ::InitializeCriticalSection(&port->cs);
    port->csInitialized = true;
    port->magic = kPortMagic;
    port->file = INVALID_HANDLE_VALUE;
    return port;
}

BOOL WINAPI EnumPortsProc(HANDLE /*hMonitor*/, LPWSTR /*pName*/, DWORD level, LPBYTE outBuffer,
    DWORD outBufferSize, LPDWORD bytesNeeded, LPDWORD countReturned)
{
    if (bytesNeeded == nullptr || countReturned == nullptr) {
        ::SetLastError(ERROR_INVALID_PARAMETER);
        return FALSE;
    }
    *bytesNeeded = 0;
    *countReturned = 0;

    if (level != 1 && level != 2) {
        ::SetLastError(ERROR_INVALID_LEVEL);
        return FALSE;
    }

    const size_t portChars = wcslen(kPortName) + 1;
    const size_t monitorChars = wcslen(kMonitorName) + 1;
    const size_t descChars = wcslen(kPortDescription) + 1;
    const size_t portBytes = portChars * sizeof(wchar_t);
    const size_t monitorBytes = monitorChars * sizeof(wchar_t);
    const size_t descBytes = descChars * sizeof(wchar_t);

    // The spooler expects monitor EnumPorts output to keep strings at the end
    // of the caller-supplied buffer (as the inbox port monitors do).  Placing
    // the strings directly after PORT_INFO_* makes the spooler reject the
    // whole port list with ERROR_INVALID_DATA.
    if (level == 1) {
        const size_t stringBytes = portBytes;
        const size_t needed = sizeof(PORT_INFO_1W) + stringBytes;
        *bytesNeeded = static_cast<DWORD>(needed);
        if (outBuffer == nullptr || outBufferSize < needed) {
            ::SetLastError(ERROR_INSUFFICIENT_BUFFER);
            return FALSE;
        }

        auto* info = reinterpret_cast<PORT_INFO_1W*>(outBuffer);
        auto* text = reinterpret_cast<wchar_t*>(outBuffer + outBufferSize - stringBytes);
        info->pName = text;
        ::StringCchCopyW(text, portChars, kPortName);
        *countReturned = 1;
        return TRUE;
    }

    const size_t stringBytes = portBytes + monitorBytes + descBytes;
    const size_t needed = sizeof(PORT_INFO_2W) + stringBytes;
    *bytesNeeded = static_cast<DWORD>(needed);
    if (outBuffer == nullptr || outBufferSize < needed) {
        ::SetLastError(ERROR_INSUFFICIENT_BUFFER);
        return FALSE;
    }

    BYTE* const bufferEnd = outBuffer + outBufferSize;
    auto* portText = reinterpret_cast<wchar_t*>(bufferEnd - portBytes);
    auto* monitorText = reinterpret_cast<wchar_t*>(bufferEnd - portBytes - monitorBytes);
    auto* descText = reinterpret_cast<wchar_t*>(bufferEnd - portBytes - monitorBytes - descBytes);
    ::StringCchCopyW(portText, portChars, kPortName);
    ::StringCchCopyW(monitorText, monitorChars, kMonitorName);
    ::StringCchCopyW(descText, descChars, kPortDescription);

    auto* info = reinterpret_cast<PORT_INFO_2W*>(outBuffer);
    info->pPortName = portText;
    info->pMonitorName = monitorText;
    info->pDescription = descText;
    info->fPortType = PORT_TYPE_WRITE;
    info->Reserved = 0;
    *countReturned = 1;
    return TRUE;
}

BOOL WINAPI OpenPortExProc(HANDLE /*hMonitor*/, HANDLE /*hMonitorPort*/, LPWSTR portName,
    LPWSTR /*printerName*/, PHANDLE outHandle, LPMONITOR2 /*monitor*/)
{
    if (outHandle == nullptr || portName == nullptr) {
        ::SetLastError(ERROR_INVALID_PARAMETER);
        return FALSE;
    }
    *outHandle = nullptr;

    if (::_wcsicmp(portName, kPortName) != 0) {
        ::SetLastError(ERROR_UNKNOWN_PORT);
        return FALSE;
    }

    PortHandle* port = CreatePortHandle();
    if (port == nullptr) {
        ::SetLastError(ERROR_NOT_ENOUGH_MEMORY);
        return FALSE;
    }
    *outHandle = port;
    return TRUE;
}

BOOL WINAPI OpenPortProc(HANDLE hMonitor, LPWSTR portName, PHANDLE outHandle)
{
    return OpenPortExProc(hMonitor, nullptr, portName, nullptr, outHandle, nullptr);
}

BOOL WINAPI StartDocPortProc(HANDLE hPort, LPWSTR printerName, DWORD jobId, DWORD level, LPBYTE docInfo)
{
    if (!IsValidHandle(hPort)) {
        ::SetLastError(ERROR_INVALID_HANDLE);
        return FALSE;
    }

    auto* port = reinterpret_cast<PortHandle*>(hPort);
    ::EnterCriticalSection(&port->cs);

    if (port->started) {
        ResetJobLocked(port);
    }

    std::wstring documentName = L"Document";
    if ((level == 1 || level == 2) && docInfo != nullptr) {
        const auto* info = reinterpret_cast<const DOC_INFO_1W*>(docInfo);
        if (info->pDocName != nullptr && info->pDocName[0] != L'\0') {
            documentName = info->pDocName;
        }
    }

    const std::wstring spoolDir = GetSpoolDirectory();
    const DWORD attributes = ::GetFileAttributesW(spoolDir.c_str());
    if (attributes == INVALID_FILE_ATTRIBUTES || (attributes & FILE_ATTRIBUTE_DIRECTORY) == 0) {
        const DWORD error = ERROR_PATH_NOT_FOUND;
        LogLine(L"StartDocPort: spool directory '%ls' is missing (error=%lu)", spoolDir.c_str(), error);
        ::LeaveCriticalSection(&port->cs);
        ::SetLastError(error);
        return FALSE;
    }

    const std::wstring stamp = UtcStamp(true);
    const unsigned long sequence = static_cast<unsigned long>(
        ::InterlockedIncrement(&g_jobSequence) & 0xFFFF);
    wchar_t baseName[160] = {};
    ::StringCchPrintfW(baseName, _countof(baseName), L"%ls_j%lu_%04lx",
        stamp.c_str(), jobId, sequence);

    port->basePath = JoinPath(spoolDir, baseName);
    port->partPath = port->basePath + L".part";
    port->metaPath = port->basePath + L".json";
    port->jobPath = port->basePath + L".job";
    port->jobId = jobId;
    port->documentName = documentName;
    port->printerName = (printerName != nullptr) ? printerName : L"";
    port->bytesWritten = 0;
    port->failed = false;
    port->lastError = 0;

    port->file = ::CreateFileW(port->partPath.c_str(), GENERIC_WRITE,
        FILE_SHARE_READ | FILE_SHARE_DELETE, nullptr, CREATE_NEW,
        FILE_ATTRIBUTE_NORMAL | FILE_FLAG_SEQUENTIAL_SCAN, nullptr);
    if (port->file == INVALID_HANDLE_VALUE) {
        const DWORD error = ::GetLastError();
        LogLine(L"StartDocPort: cannot create '%ls' (error=%lu)", port->partPath.c_str(), error);
        port->basePath.clear();
        port->partPath.clear();
        port->metaPath.clear();
        port->jobPath.clear();
        ::LeaveCriticalSection(&port->cs);
        ::SetLastError(error);
        return FALSE;
    }

    port->started = true;
    LogLine(L"StartDocPort: job=%lu printer='%ls' document='%ls'",
        jobId, port->printerName.c_str(), documentName.c_str());
    ::LeaveCriticalSection(&port->cs);
    return TRUE;
}

BOOL WINAPI WritePortProc(HANDLE hPort, LPBYTE buffer, DWORD bufferSize, LPDWORD bytesWritten)
{
    if (bytesWritten != nullptr) {
        *bytesWritten = 0;
    }
    if (!IsValidHandle(hPort)) {
        ::SetLastError(ERROR_INVALID_HANDLE);
        return FALSE;
    }

    auto* port = reinterpret_cast<PortHandle*>(hPort);
    ::EnterCriticalSection(&port->cs);

    if (!port->started || port->file == INVALID_HANDLE_VALUE) {
        ::LeaveCriticalSection(&port->cs);
        ::SetLastError(ERROR_INVALID_HANDLE);
        return FALSE;
    }
    if (port->failed) {
        const DWORD error = port->lastError != 0 ? port->lastError : ERROR_WRITE_FAULT;
        ::LeaveCriticalSection(&port->cs);
        ::SetLastError(error);
        return FALSE;
    }
    if (buffer == nullptr && bufferSize != 0) {
        port->failed = true;
        port->lastError = ERROR_INVALID_PARAMETER;
        ::LeaveCriticalSection(&port->cs);
        ::SetLastError(ERROR_INVALID_PARAMETER);
        return FALSE;
    }

    DWORD total = 0;
    DWORD error = 0;
    while (total < bufferSize) {
        const DWORD chunk = (bufferSize - total > 0x100000) ? 0x100000 : (bufferSize - total);
        DWORD written = 0;
        if (!::WriteFile(port->file, buffer + total, chunk, &written, nullptr)) {
            error = ::GetLastError();
            break;
        }
        if (written == 0) {
            error = ERROR_DISK_FULL;
            break;
        }
        total += written;
    }

    port->bytesWritten += total;
    if (bytesWritten != nullptr) {
        *bytesWritten = total;
    }

    if (error != 0) {
        port->failed = true;
        port->lastError = error;
        LogLine(L"WritePort: job=%lu write failed after %llu bytes (error=%lu)",
            port->jobId, port->bytesWritten, error);
        ::LeaveCriticalSection(&port->cs);
        ::SetLastError(error);
        return FALSE;
    }

    ::LeaveCriticalSection(&port->cs);
    return TRUE;
}

BOOL WINAPI ReadPortProc(HANDLE /*hPort*/, LPBYTE /*buffer*/, DWORD /*bufferSize*/, LPDWORD bytesRead)
{
    if (bytesRead != nullptr) {
        *bytesRead = 0;
    }
    ::SetLastError(ERROR_NOT_SUPPORTED);
    return FALSE;
}

// Tell the spooler that the job has really been sent (to the VPrint Router
// queue).  Without this acknowledgement jobs stay in the Windows print queue
// with the "Complete" status forever.
void MarkJobSentToPrinter(const std::wstring& printerName, DWORD jobId)
{
    if (printerName.empty() || jobId == 0) {
        return;
    }

    HANDLE printer = nullptr;
    if (!::OpenPrinterW(const_cast<LPWSTR>(printerName.c_str()), &printer, nullptr)) {
        LogLine(L"MarkJobSentToPrinter: OpenPrinter '%ls' failed for job=%lu (error=%lu)",
            printerName.c_str(), jobId, ::GetLastError());
        return;
    }

    if (::SetJobW(printer, jobId, 0, nullptr, JOB_CONTROL_SENT_TO_PRINTER)) {
        LogLine(L"MarkJobSentToPrinter: job=%lu completed in spooler", jobId);
    } else {
        LogLine(L"MarkJobSentToPrinter: SetJob(SENT_TO_PRINTER) failed for job=%lu (error=%lu)",
            jobId, ::GetLastError());
    }
    ::ClosePrinter(printer);
}

BOOL WINAPI EndDocPortProc(HANDLE hPort)
{
    if (!IsValidHandle(hPort)) {
        ::SetLastError(ERROR_INVALID_HANDLE);
        return FALSE;
    }

    auto* port = reinterpret_cast<PortHandle*>(hPort);
    ::EnterCriticalSection(&port->cs);

    if (!port->started) {
        ::LeaveCriticalSection(&port->cs);
        return TRUE;
    }

    bool ok = !port->failed;
    DWORD error = port->lastError;
    if (error == 0) {
        error = ERROR_WRITE_FAULT;
    }

    if (port->file != INVALID_HANDLE_VALUE) {
        if (ok && !::FlushFileBuffers(port->file)) {
            error = ::GetLastError();
            ok = false;
        }
        if (!::CloseHandle(port->file)) {
            if (ok) {
                error = ::GetLastError();
            }
            ok = false;
        }
        port->file = INVALID_HANDLE_VALUE;
    }

    if (ok && port->bytesWritten == 0) {
        error = ERROR_EMPTY;
        ok = false;
    }

    if (ok && !WriteMetadata(port->metaPath, port->jobId, port->documentName, port->printerName)) {
        error = ::GetLastError();
        if (error == 0) {
            error = ERROR_WRITE_FAULT;
        }
        ok = false;
    }

    if (ok) {
        if (!::MoveFileExW(port->partPath.c_str(), port->jobPath.c_str(),
                MOVEFILE_WRITE_THROUGH | MOVEFILE_REPLACE_EXISTING)) {
            error = ::GetLastError();
            ok = false;
        }
    }

    if (!ok) {
        LogLine(L"EndDocPort: job=%lu failed (error=%lu)", port->jobId, error);
        if (!port->partPath.empty()) {
            ::DeleteFileW(port->partPath.c_str());
        }
        if (!port->metaPath.empty()) {
            ::DeleteFileW(port->metaPath.c_str());
        }
        if (!port->jobPath.empty()) {
            ::DeleteFileW(port->jobPath.c_str());
        }
        ClearJobLocked(port, false);
        ::LeaveCriticalSection(&port->cs);
        ::SetLastError(error);
        return FALSE;
    }

    LogLine(L"EndDocPort: job=%lu committed (%llu bytes) -> '%ls'",
        port->jobId, port->bytesWritten, port->jobPath.c_str());
    const std::wstring printerName = port->printerName;
    const DWORD jobId = port->jobId;
    ClearJobLocked(port, false);
    ::LeaveCriticalSection(&port->cs);

    // Signal end-of-job only after EndDocPort has finished writing the job;
    // the spooler removes the job from the Windows print queue on success.
    MarkJobSentToPrinter(printerName, jobId);
    return TRUE;
}

BOOL WINAPI ClosePortProc(HANDLE hPort)
{
    if (!IsValidHandle(hPort)) {
        ::SetLastError(ERROR_INVALID_HANDLE);
        return FALSE;
    }

    auto* port = reinterpret_cast<PortHandle*>(hPort);
    port->magic = 0;
    if (port->csInitialized) {
        ::EnterCriticalSection(&port->cs);
        ResetJobLocked(port);
        ::LeaveCriticalSection(&port->cs);
        ::DeleteCriticalSection(&port->cs);
        port->csInitialized = false;
    }
    delete port;
    return TRUE;
}

// Optional MONITOR2 entry points.  VPrint Router does not implement UI-based
// port management, configuration or XCV; the installer registers the port.
BOOL WINAPI AddPortStub(HANDLE, LPWSTR, HWND, LPWSTR)
{
    ::SetLastError(ERROR_NOT_SUPPORTED);
    return FALSE;
}

BOOL WINAPI AddPortExStub(HANDLE, LPWSTR, DWORD, LPBYTE, LPWSTR)
{
    ::SetLastError(ERROR_NOT_SUPPORTED);
    return FALSE;
}

BOOL WINAPI ConfigurePortStub(HANDLE, LPWSTR, HWND, LPWSTR)
{
    ::SetLastError(ERROR_NOT_SUPPORTED);
    return FALSE;
}

BOOL WINAPI DeletePortStub(HANDLE, LPWSTR, HWND, LPWSTR)
{
    ::SetLastError(ERROR_NOT_SUPPORTED);
    return FALSE;
}

BOOL WINAPI GetPrinterDataFromPortStub(HANDLE, DWORD, LPWSTR, LPWSTR, DWORD, LPWSTR, DWORD, LPDWORD)
{
    ::SetLastError(ERROR_NOT_SUPPORTED);
    return FALSE;
}

BOOL WINAPI SetPortTimeOutsStub(HANDLE, LPCOMMTIMEOUTS, DWORD)
{
    ::SetLastError(ERROR_NOT_SUPPORTED);
    return FALSE;
}

BOOL WINAPI XcvOpenPortStub(HANDLE, LPCWSTR, ACCESS_MASK, PHANDLE)
{
    ::SetLastError(ERROR_NOT_SUPPORTED);
    return FALSE;
}

DWORD WINAPI XcvDataPortStub(HANDLE, LPCWSTR, PBYTE, DWORD, PBYTE, DWORD, PDWORD bytesNeeded)
{
    if (bytesNeeded != nullptr) {
        *bytesNeeded = 0;
    }
    return ERROR_NOT_SUPPORTED;
}

BOOL WINAPI XcvClosePortStub(HANDLE)
{
    return FALSE;
}

VOID WINAPI ShutdownProc(HANDLE)
{
    LogLine(L"Monitor shutdown");
}

} // namespace

extern "C" LPMONITOR2 WINAPI InitializePrintMonitor2(PMONITORINIT /*monitorInit*/, PHANDLE monitorHandle)
{
    if (monitorHandle != nullptr) {
        *monitorHandle = reinterpret_cast<HANDLE>(kMonitorHandle);
    }

    g_monitor = {};
    g_monitor.cbSize = sizeof(MONITOR2);
    g_monitor.pfnEnumPorts = EnumPortsProc;
    g_monitor.pfnOpenPort = OpenPortProc;
    g_monitor.pfnOpenPortEx = OpenPortExProc;
    g_monitor.pfnStartDocPort = StartDocPortProc;
    g_monitor.pfnWritePort = WritePortProc;
    g_monitor.pfnReadPort = ReadPortProc;
    g_monitor.pfnEndDocPort = EndDocPortProc;
    g_monitor.pfnClosePort = ClosePortProc;
    g_monitor.pfnAddPort = AddPortStub;
    g_monitor.pfnAddPortEx = AddPortExStub;
    g_monitor.pfnConfigurePort = ConfigurePortStub;
    g_monitor.pfnDeletePort = DeletePortStub;
    g_monitor.pfnGetPrinterDataFromPort = GetPrinterDataFromPortStub;
    g_monitor.pfnSetPortTimeOuts = SetPortTimeOutsStub;
    g_monitor.pfnXcvOpenPort = XcvOpenPortStub;
    g_monitor.pfnXcvDataPort = XcvDataPortStub;
    g_monitor.pfnXcvClosePort = XcvClosePortStub;
    g_monitor.pfnShutdown = ShutdownProc;

    LogLine(L"Monitor initialized");
    return &g_monitor;
}

BOOL WINAPI DllMain(HINSTANCE module, DWORD reason, LPVOID /*reserved*/)
{
    if (reason == DLL_PROCESS_ATTACH) {
        ::DisableThreadLibraryCalls(module);
    }
    return TRUE;
}
