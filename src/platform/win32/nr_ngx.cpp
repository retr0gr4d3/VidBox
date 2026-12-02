// nr.h on NVIDIA NGX (Windows): DLSS Neural Rendering, NGX feature 18, through the public NGX API (DLSS SDK) on the
// renderer's D3D12 device. VidBox identifies itself with its own project ID; NGX's driver loads the NR runtime
// (nvngx_dlssnr.dll) from NrRuntimeDir() or the app folder and decides whether this GPU/driver may run it.
//
// Per frame (all queued, no CPU waits): CUDA copies the frame into a shared D3D12 texture and signals a shared
// fence; NR's queue waits for it, evaluates into a second shared texture and signals; CUDA waits and copies back.
#include "nr.h"
#include "common.h"

#include <windows.h>
#include <d3d12.h>
#include <cuda_runtime.h>

#include "nvsdk_ngx.h"
#include "nvsdk_ngx_helpers.h"

#include <cstdio>
#include <cstring>
#include <filesystem>
#include <mutex>

namespace {

// VidBox's own NGX project ID (a random GUID made for this app).
const char kProjectId[] = "f0599986-985b-4529-b742-6ecd21960510";
const char kEngineVersion[] = "1.0";
const NVSDK_NGX_Feature kFeatureNR = NVSDK_NGX_Feature(18);  // NVSDK_NGX_Feature_Reserved18 in the public SDK

std::mutex g_mu;
ID3D12Device* g_device = nullptr;
bool g_tried = false, g_ok = false;
std::string g_status;
std::wstring g_runtimeDirW, g_dataDirW;
const wchar_t* g_paths[1] = {};

template <typename T>
void SafeRelease(T*& p) {
  if (p) { p->Release(); p = nullptr; }
}

std::string ResultString(NVSDK_NGX_Result r) {
  char buf[16];
  snprintf(buf, sizeof(buf), "0x%08X", unsigned(r));
  std::string s = buf;
  switch (r) {
    case NVSDK_NGX_Result_FAIL_FeatureNotSupported: s += " (not supported on this GPU, driver or runtime)"; break;
    case NVSDK_NGX_Result_FAIL_PlatformError: s += " (platform error)"; break;
    case NVSDK_NGX_Result_FAIL_FeatureNotFound: s += " (feature not found: is nvngx_dlssnr.dll in place?)"; break;
    case NVSDK_NGX_Result_FAIL_InvalidParameter: s += " (invalid parameter)"; break;
    case NVSDK_NGX_Result_FAIL_NotInitialized: s += " (NGX not initialized)"; break;
    case NVSDK_NGX_Result_FAIL_UnsupportedInputFormat: s += " (unsupported input format)"; break;
    case NVSDK_NGX_Result_FAIL_UnableToInitializeFeature: s += " (unable to initialize the feature)"; break;
    case NVSDK_NGX_Result_FAIL_OutOfDate: s += " (driver out of date)"; break;
    case NVSDK_NGX_Result_FAIL_OutOfGPUMemory: s += " (out of GPU memory)"; break;
    case NVSDK_NGX_Result_FAIL_Denied: s += " (denied by the driver)"; break;
    default: break;
  }
  return s;
}

// NGX's log lines that matter here: problems, and what it did about NR. (It also starts every other feature it
// finds, and logs each step of that.)
void NVSDK_CONV OnNgxLog(const char* msg, NVSDK_NGX_Logging_Level, NVSDK_NGX_Feature) {
  if (!msg) return;
  static const char* kKeep[] = {"error", "Error", "ERROR", "fail", "Fail", "denied", "Denied", "not supported",
                                "dlssnr", "DLSSNR", "MapProjectId", "Loading", "CreateFeature"};
  bool keep = false;
  for (const char* k : kKeep)
    if (strstr(msg, k)) { keep = true; break; }
  if (!keep || strstr(msg, "from cache")) return;
  // NGX first looks for its core next to the app (always missing: it comes from the driver), and checks every
  // feature against the driver's deny list; only NR's entry is interesting.
  if (strstr(msg, "NGXLoadLibrary") || (strstr(msg, "IsFeatureDenied") && !strstr(msg, "dlssnr"))) return;
  std::string s = msg;
  while (!s.empty() && (s.back() == '\n' || s.back() == '\r')) s.pop_back();
  LogF("ngx: %s", s.c_str());
}

struct SharedTex {
  ID3D12Resource* res = nullptr;
  cudaExternalMemory_t mem = nullptr;
  cudaMipmappedArray_t mip = nullptr;
  cudaArray_t arr = nullptr;

  bool Create(ID3D12Device* dev, int w, int h, bool uav, std::string* err) {
    D3D12_HEAP_PROPERTIES hp = {};
    hp.Type = D3D12_HEAP_TYPE_DEFAULT;
    D3D12_RESOURCE_DESC d = {};
    d.Dimension = D3D12_RESOURCE_DIMENSION_TEXTURE2D;
    d.Width = UINT64(w);
    d.Height = UINT(h);
    d.DepthOrArraySize = 1;
    d.MipLevels = 1;
    d.Format = DXGI_FORMAT_R8G8B8A8_UNORM;
    d.SampleDesc.Count = 1;
    d.Flags = uav ? D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS : D3D12_RESOURCE_FLAG_NONE;
    if (FAILED(dev->CreateCommittedResource(&hp, D3D12_HEAP_FLAG_SHARED, &d, D3D12_RESOURCE_STATE_COMMON, nullptr,
                                            IID_PPV_ARGS(&res)))) {
      if (err) *err = "could not create a D3D12 texture";
      return false;
    }
    HANDLE sh = nullptr;
    if (FAILED(dev->CreateSharedHandle(res, nullptr, GENERIC_ALL, nullptr, &sh))) {
      if (err) *err = "CreateSharedHandle failed";
      return false;
    }
    D3D12_RESOURCE_ALLOCATION_INFO ai = dev->GetResourceAllocationInfo(0, 1, &d);
    cudaExternalMemoryHandleDesc md = {};
    md.type = cudaExternalMemoryHandleTypeD3D12Resource;
    md.handle.win32.handle = sh;
    md.size = ai.SizeInBytes;
    md.flags = cudaExternalMemoryDedicated;
    cudaError_t e = cudaImportExternalMemory(&mem, &md);
    CloseHandle(sh);
    if (e == cudaSuccess) {
      cudaExternalMemoryMipmappedArrayDesc ad = {};
      ad.formatDesc = cudaCreateChannelDesc(8, 8, 8, 8, cudaChannelFormatKindUnsigned);
      ad.extent = make_cudaExtent(size_t(w), size_t(h), 0);
      ad.numLevels = 1;
      if (uav) ad.flags = cudaArraySurfaceLoadStore;
      e = cudaExternalMemoryGetMappedMipmappedArray(&mip, mem, &ad);
      if (e == cudaSuccess) e = cudaGetMipmappedArrayLevel(&arr, mip, 0);
    }
    if (e != cudaSuccess) {
      if (err) *err = std::string("CUDA could not import a D3D12 texture: ") + cudaGetErrorString(e);
      return false;
    }
    return true;
  }
  void Release() {
    if (mip) { cudaFreeMipmappedArray(mip); mip = nullptr; }
    arr = nullptr;
    if (mem) { cudaDestroyExternalMemory(mem); mem = nullptr; }
    SafeRelease(res);
  }
};

void Transition(ID3D12GraphicsCommandList* l, ID3D12Resource* r, D3D12_RESOURCE_STATES a, D3D12_RESOURCE_STATES b) {
  D3D12_RESOURCE_BARRIER br = {};
  br.Type = D3D12_RESOURCE_BARRIER_TYPE_TRANSITION;
  br.Transition.pResource = r;
  br.Transition.Subresource = D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES;
  br.Transition.StateBefore = a;
  br.Transition.StateAfter = b;
  l->ResourceBarrier(1, &br);
}

void SetSubrect(NVSDK_NGX_Parameter* p, const char* prefix, int w, int h) {
  char k[96];
  snprintf(k, sizeof(k), "%sSubrectBaseX", prefix);
  NVSDK_NGX_Parameter_SetUI(p, k, 0);
  snprintf(k, sizeof(k), "%sSubrectBaseY", prefix);
  NVSDK_NGX_Parameter_SetUI(p, k, 0);
  snprintf(k, sizeof(k), "%sSubrectWidth", prefix);
  NVSDK_NGX_Parameter_SetUI(p, k, unsigned(w));
  snprintf(k, sizeof(k), "%sSubrectHeight", prefix);
  NVSDK_NGX_Parameter_SetUI(p, k, unsigned(h));
}

}  // namespace

void NrSetDevice(void* device) {
  std::lock_guard<std::mutex> l(g_mu);
  g_device = static_cast<ID3D12Device*>(device);
}

bool NrCompiledIn() { return true; }

std::string NrRuntimeDir() { return PathUtf8(ExeDir() / "dlss"); }

bool NrRuntimePresent() {
  std::error_code ec;
  return std::filesystem::exists(ExeDir() / "dlss" / "nvngx_dlssnr.dll", ec) ||
         std::filesystem::exists(ExeDir() / "nvngx_dlssnr.dll", ec);
}

std::string NrStatus() {
  std::lock_guard<std::mutex> l(g_mu);
  return g_status;
}

bool NrInitLibrary() {
  std::lock_guard<std::mutex> l(g_mu);
  if (g_tried) return g_ok;
  if (!g_device) { g_status = "No D3D12 device."; return false; }
  if (!NrRuntimePresent()) {
    // Not cached: the user may add the file while VidBox runs.
    g_status = "nvngx_dlssnr.dll not found. Put your copy in " + NrRuntimeDir() + ".";
    return false;
  }
  g_tried = true;
  g_runtimeDirW = (ExeDir() / "dlss").wstring();
  std::filesystem::path data = AppDataDir() / "ngx";
  std::error_code ec;
  std::filesystem::create_directories(data, ec);
  g_dataDirW = data.wstring();
  g_paths[0] = g_runtimeDirW.c_str();

  NVSDK_NGX_FeatureCommonInfo info = {};
  info.PathListInfo.Path = g_paths;
  info.PathListInfo.Length = 1;
  info.LoggingInfo.LoggingCallback = OnNgxLog;
  info.LoggingInfo.MinimumLoggingLevel = NVSDK_NGX_LOGGING_LEVEL_ON;
  info.LoggingInfo.DisableOtherLoggingSinks = true;
  double t0 = NowSec();
  NVSDK_NGX_Result r = NVSDK_NGX_D3D12_Init_with_ProjectID(kProjectId, NVSDK_NGX_ENGINE_TYPE_CUSTOM, kEngineVersion,
                                                           g_dataDirW.c_str(), g_device, &info);
  if (NVSDK_NGX_FAILED(r)) {
    g_status = "NGX failed to start: " + ResultString(r);
    LogF("nr: %s", g_status.c_str());
    return false;
  }
  g_ok = true;
  g_status.clear();
  LogF("nr: NGX started in %.0f ms (runtime folder %s)", (NowSec() - t0) * 1000, NrRuntimeDir().c_str());
  return true;
}

void NrShutdownLibrary() {
  std::lock_guard<std::mutex> l(g_mu);
  if (g_ok && g_device) NVSDK_NGX_D3D12_Shutdown1(g_device);
  g_ok = g_tried = false;
  g_device = nullptr;
}

// ------------------------------------------------------------------ NeuralRender

struct NeuralRender::Impl {
  ID3D12Device* dev = nullptr;
  ID3D12CommandQueue* queue = nullptr;
  ID3D12CommandAllocator* alloc[2] = {};
  UINT64 allocDone[2] = {};
  int allocIndex = 0;
  ID3D12GraphicsCommandList* list = nullptr;
  ID3D12Fence* fence = nullptr;  // CUDA signals odd values (input copied), the queue even ones (output written)
  UINT64 value = 0;
  HANDLE event = nullptr;
  cudaExternalSemaphore_t sem = nullptr;
  SharedTex in, out;
  NVSDK_NGX_Handle* handle = nullptr;
  NVSDK_NGX_Parameter* params = nullptr;
  GpuStream stream = nullptr;
  int w = 0, h = 0;
  bool ready = false;

  void WaitFence(UINT64 v) {
    if (fence && fence->GetCompletedValue() < v) {
      fence->SetEventOnCompletion(v, event);
      WaitForSingleObject(event, 5000);
    }
  }
  // Submits the recorded list after the queue has waited for `waitValue`, then signals ++value.
  void Submit(UINT64 waitValue) {
    list->Close();
    if (waitValue) queue->Wait(fence, waitValue);
    ID3D12CommandList* lists[] = {list};
    queue->ExecuteCommandLists(1, lists);
    queue->Signal(fence, ++value);
    allocDone[allocIndex] = value;
  }
  void Begin() {
    allocIndex ^= 1;
    WaitFence(allocDone[allocIndex]);
    alloc[allocIndex]->Reset();
    list->Reset(alloc[allocIndex], nullptr);
  }
};

NeuralRender::NeuralRender() : impl_(std::make_unique<Impl>()) {}
NeuralRender::~NeuralRender() { Shutdown(); }

bool NeuralRender::Ready() const { return impl_->ready; }

bool NeuralRender::Init(int width, int height, int preset, GpuStream stream, std::string* err) {
  Shutdown();
  if (!NrInitLibrary()) { if (err) *err = NrStatus(); return false; }
  Impl& m = *impl_;
  {
    std::lock_guard<std::mutex> l(g_mu);
    m.dev = g_device;
  }
  m.stream = stream;
  m.w = width;
  m.h = height;
  auto fail = [&](const std::string& msg) {
    if (err) *err = msg;
    Shutdown();
    return false;
  };

  D3D12_COMMAND_QUEUE_DESC qd = {};
  qd.Type = D3D12_COMMAND_LIST_TYPE_DIRECT;
  if (FAILED(m.dev->CreateCommandQueue(&qd, IID_PPV_ARGS(&m.queue)))) return fail("CreateCommandQueue failed");
  for (auto& a : m.alloc)
    if (FAILED(m.dev->CreateCommandAllocator(D3D12_COMMAND_LIST_TYPE_DIRECT, IID_PPV_ARGS(&a))))
      return fail("CreateCommandAllocator failed");
  if (FAILED(m.dev->CreateCommandList(0, D3D12_COMMAND_LIST_TYPE_DIRECT, m.alloc[0], nullptr, IID_PPV_ARGS(&m.list))))
    return fail("CreateCommandList failed");
  if (FAILED(m.dev->CreateFence(0, D3D12_FENCE_FLAG_SHARED, IID_PPV_ARGS(&m.fence)))) return fail("CreateFence failed");
  m.event = CreateEventW(nullptr, FALSE, FALSE, nullptr);
  HANDLE fh = nullptr;
  if (FAILED(m.dev->CreateSharedHandle(m.fence, nullptr, GENERIC_ALL, nullptr, &fh))) return fail("CreateSharedHandle failed");
  cudaExternalSemaphoreHandleDesc sd = {};
  sd.type = cudaExternalSemaphoreHandleTypeD3D12Fence;
  sd.handle.win32.handle = fh;
  cudaError_t ce = cudaImportExternalSemaphore(&m.sem, &sd);
  CloseHandle(fh);
  if (ce != cudaSuccess) return fail(std::string("CUDA could not import the D3D12 fence: ") + cudaGetErrorString(ce));

  std::string terr;
  if (!m.in.Create(m.dev, width, height, false, &terr) || !m.out.Create(m.dev, width, height, true, &terr))
    return fail(terr);

  NVSDK_NGX_Result r = NVSDK_NGX_D3D12_AllocateParameters(&m.params);
  if (NVSDK_NGX_FAILED(r)) return fail("NGX AllocateParameters failed: " + ResultString(r));
  NVSDK_NGX_Parameter* p = m.params;
  NVSDK_NGX_Parameter_SetUI(p, NVSDK_NGX_Parameter_CreationNodeMask, 1);
  NVSDK_NGX_Parameter_SetUI(p, NVSDK_NGX_Parameter_VisibilityNodeMask, 1);
  NVSDK_NGX_Parameter_SetUI(p, NVSDK_NGX_Parameter_Width, unsigned(width));
  NVSDK_NGX_Parameter_SetUI(p, NVSDK_NGX_Parameter_Height, unsigned(height));
  NVSDK_NGX_Parameter_SetUI(p, NVSDK_NGX_Parameter_OutWidth, unsigned(width));
  NVSDK_NGX_Parameter_SetUI(p, NVSDK_NGX_Parameter_OutHeight, unsigned(height));
  NVSDK_NGX_Parameter_SetI(p, NVSDK_NGX_Parameter_PerfQualityValue, 0);
  NVSDK_NGX_Parameter_SetUI(p, "DLSSNR.Width", unsigned(width));
  NVSDK_NGX_Parameter_SetUI(p, "DLSSNR.Height", unsigned(height));
  NVSDK_NGX_Parameter_SetUI(p, "DLSSNR.Hint.Render.Preset", unsigned(preset));

  double t0 = NowSec();
  m.list->Close();  // created open; Begin() resets it
  m.Begin();
  r = NVSDK_NGX_D3D12_CreateFeature(m.list, kFeatureNR, p, &m.handle);
  m.Submit(0);
  m.WaitFence(m.value);
  if (NVSDK_NGX_FAILED(r) || !m.handle) return fail("DLSS NR could not start: " + ResultString(r));

  // Per-frame inputs that don't change.
  NVSDK_NGX_Parameter_SetD3d12Resource(p, "DLSSNR.Color", m.in.res);
  NVSDK_NGX_Parameter_SetD3d12Resource(p, "DLSSNR.Output", m.out.res);
  SetSubrect(p, "DLSSNR.Color", width, height);
  SetSubrect(p, "DLSSNR.Output", width, height);

  m.ready = true;
  width_ = width;
  height_ = height;
  preset_ = preset;
  LogF("nr: DLSS NR %dx%d preset %d ready in %.0f ms", width, height, preset, (NowSec() - t0) * 1000);
  return true;
}

void NeuralRender::Shutdown() {
  Impl& m = *impl_;
  if (m.stream) cudaStreamSynchronize(m.stream);  // CUDA may still use the shared textures
  m.WaitFence(m.value);
  if (m.handle) { NVSDK_NGX_D3D12_ReleaseFeature(m.handle); m.handle = nullptr; }
  if (m.params) { NVSDK_NGX_D3D12_DestroyParameters(m.params); m.params = nullptr; }
  m.in.Release();
  m.out.Release();
  if (m.sem) { cudaDestroyExternalSemaphore(m.sem); m.sem = nullptr; }
  SafeRelease(m.list);
  for (auto& a : m.alloc) SafeRelease(a);
  SafeRelease(m.fence);
  SafeRelease(m.queue);
  if (m.event) { CloseHandle(m.event); m.event = nullptr; }
  m.value = 0;
  m.allocDone[0] = m.allocDone[1] = 0;
  m.ready = false;
  m.dev = nullptr;
  m.stream = nullptr;
  width_ = height_ = 0;
  preset_ = -1;
}

bool NeuralRender::Run(const GpuImage& in, GpuImage& out, const NrParams& prm, bool reset) {
  Impl& m = *impl_;
  if (!m.ready || in.width != m.w || in.height != m.h || out.width != m.w || out.height != m.h) return false;
  size_t rowBytes = size_t(m.w) * 4;

  // CUDA: frame -> input texture, then signal.
  if (cudaMemcpy2DToArrayAsync(m.in.arr, 0, 0, in.ptr, in.pitch, rowBytes, size_t(m.h), cudaMemcpyDeviceToDevice,
                               m.stream) != cudaSuccess)
    return false;
  cudaExternalSemaphoreSignalParams sp = {};
  sp.params.fence.value = ++m.value;
  if (cudaSignalExternalSemaphoresAsync(&m.sem, &sp, 1, m.stream) != cudaSuccess) return false;
  UINT64 inputReady = m.value;

  // D3D12: evaluate.
  m.Begin();
  Transition(m.list, m.in.res, D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE);
  Transition(m.list, m.out.res, D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_UNORDERED_ACCESS);
  NVSDK_NGX_Parameter* p = m.params;
  NVSDK_NGX_Parameter_SetI(p, "DLSSNR.Style", prm.style);
  NVSDK_NGX_Parameter_SetF(p, "DLSSNR.Intensity", prm.intensity);
  NVSDK_NGX_Parameter_SetF(p, "DLSSNR.LocalToneStrength", prm.tone);
  NVSDK_NGX_Parameter_SetF(p, "DLSSNR.LocalStructureStrength", prm.structure);
  NVSDK_NGX_Parameter_SetF(p, "DLSSNR.SkinStructureStrength", prm.skin);
  NVSDK_NGX_Parameter_SetI(p, "DLSSNR.UseAutoMask", prm.autoMask ? 1 : 0);
  NVSDK_NGX_Parameter_SetI(p, "DLSSNR.Reset", reset ? 1 : 0);
  NVSDK_NGX_Result r = NVSDK_NGX_D3D12_EvaluateFeature(m.list, m.handle, p, nullptr);
  Transition(m.list, m.in.res, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE, D3D12_RESOURCE_STATE_COMMON);
  Transition(m.list, m.out.res, D3D12_RESOURCE_STATE_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_COMMON);
  m.Submit(inputReady);  // even on failure, so CUDA and D3D12 stay in step

  // CUDA: wait for the output, then copy it back.
  cudaExternalSemaphoreWaitParams wp = {};
  wp.params.fence.value = m.value;
  if (cudaWaitExternalSemaphoresAsync(&m.sem, &wp, 1, m.stream) != cudaSuccess) return false;
  if (NVSDK_NGX_FAILED(r)) {
    static int logged = 0;
    if (logged++ < 5) LogF("nr: EvaluateFeature failed: %s", ResultString(r).c_str());
    return false;
  }
  return cudaMemcpy2DFromArrayAsync(out.ptr, out.pitch, m.out.arr, 0, 0, rowBytes, size_t(m.h),
                                    cudaMemcpyDeviceToDevice, m.stream) == cudaSuccess;
}
