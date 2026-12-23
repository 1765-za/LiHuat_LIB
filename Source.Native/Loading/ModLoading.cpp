#include <windows.h>

#using <System.Runtime.dll>

using namespace System;
using namespace System::IO;
using namespace System::Reflection;

#pragma managed(push, off)
static HANDLE worker = nullptr;
static DWORD startError = ERROR_SUCCESS;
static DWORD JoinWorker()
{
    if (!worker) return startError;
    DWORD result = WaitForSingleObject(worker, INFINITE);
    if (result != WAIT_OBJECT_0) return GetLastError();
    CloseHandle(worker);
    worker = nullptr;
    return ERROR_SUCCESS;
}
#pragma managed(pop)

namespace LihuatLoading
{
    ref class CaptureResult abstract sealed
    {
    internal:
        static Object^ value;
        static Exception^ failure;
    };

    public ref class Bootstrap abstract sealed
    {
    public:
        static Object^ Take()
        {
            DWORD error = JoinWorker();
            if (error != ERROR_SUCCESS)
                throw gcnew InvalidOperationException("Native mod capture failed to join: " + error.ToString());
            if (CaptureResult::failure != nullptr)
                throw gcnew InvalidOperationException("Native mod capture failed.", CaptureResult::failure);
            Object^ result = CaptureResult::value;
            CaptureResult::value = nullptr;
            return result;
        }
    };
}

static void CaptureManaged()
{
    try
    {
        String^ folder = Path::GetDirectoryName(Assembly::GetExecutingAssembly()->Location);
        Assembly^ library = Assembly::LoadFrom(Path::Combine(folder, "lihuat_lib.dll"));
        Type^ capture = library->GetType("LihuatLib.Loading.ModLoadingCapture", true);
        MethodInfo^ entry = capture->GetMethod("StartEarly", BindingFlags::Static | BindingFlags::NonPublic);
        if (entry == nullptr)
            entry = capture->GetMethod("Create", BindingFlags::Static | BindingFlags::NonPublic);
        LihuatLoading::CaptureResult::value = entry->Invoke(nullptr, nullptr);
    }
    catch (Exception^ error) { LihuatLoading::CaptureResult::failure = error; }
}

#pragma managed(push, off)
static DWORD WINAPI Capture(void*) { CaptureManaged(); return 0; }
BOOL WINAPI DllMain(HINSTANCE, DWORD reason, LPVOID)
{
    if (reason == DLL_PROCESS_ATTACH)
    {
        // The worker crosses into the CLR only after the Windows loader releases its lock.
        worker = CreateThread(nullptr, 0, Capture, nullptr, 0, nullptr);
        if (!worker) startError = GetLastError();
    }
    return TRUE;
}
#pragma managed(pop)
