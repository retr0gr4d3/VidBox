#pragma once
// DLSS Neural Rendering ("DLSS 5 NR", NVIDIA NGX feature 18): AI relighting and detail enhancement of each frame,
// at the same resolution. One backend is compiled in:
//   platform/win32/nr_ngx.cpp  Windows, built with NVIDIA's NGX SDK (sdk/ngx). Runs through the public NGX API on
//                              the renderer's D3D12 device, with CUDA <-> D3D12 interop for the frames.
//   nr_none.cpp                Everything else: unavailable.
// The NR runtime (nvngx_dlssnr.dll) is not shipped with VidBox. Users put their own copy in NrRuntimeDir().
#include "gpu/kernels.h"

#include <memory>
#include <string>

struct NrParams {
  int style = 1;            // 0 default, 1 natural, 2 cinematic (higher values are experimental)
  float intensity = 1.0f;   // overall strength
  float tone = 1.0f;        // local tone / lighting
  float structure = 1.0f;   // local structure / micro detail
  float skin = -1.0f;       // skin detail; < 0 keeps the model's default
  bool autoMask = false;    // let the model mask out UI/HUD by itself
};

// The renderer's graphics device (Renderer::NativeDevice), set once it exists. nullptr disables NR.
void NrSetDevice(void* device);
// Starts NGX on that device (first call only; takes a moment). Thread-safe. Returns false if NR is unavailable;
// NrStatus() then says why.
bool NrInitLibrary();
// Stops NGX. Call after every NeuralRender is gone and before the device is destroyed.
void NrShutdownLibrary();
// True if this build has an NR backend at all.
bool NrCompiledIn();
// Where the user's nvngx_dlssnr.dll goes ("" when not compiled in), and whether it is there.
std::string NrRuntimeDir();
bool NrRuntimePresent();
// Why NR is unavailable (empty when it works or hasn't been tried).
std::string NrStatus();

class NeuralRender {
 public:
  NeuralRender();
  ~NeuralRender();
  // preset: the model preset (0..3; 3 is the current default). `stream` is the GPU stream Run works on.
  bool Init(int width, int height, int preset, GpuStream stream, std::string* err);
  void Shutdown();
  bool Ready() const;
  bool Matches(int width, int height, int preset) const {
    return Ready() && width == width_ && height == height_ && preset == preset_;
  }
  int Width() const { return width_; }
  int Height() const { return height_; }
  // Processes `in` into `out` (both Width() x Height(); they may be the same image). Queued on the stream.
  // reset drops the model's temporal history (first frame, cuts, frames processed independently).
  bool Run(const GpuImage& in, GpuImage& out, const NrParams& p, bool reset);

  struct Impl;

 private:
  std::unique_ptr<Impl> impl_;
  int width_ = 0, height_ = 0, preset_ = -1;
};
