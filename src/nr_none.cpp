// nr.h without a backend: DLSS Neural Rendering is unavailable.
#include "nr.h"

void NrSetDevice(void*) {}
bool NrInitLibrary() { return false; }
void NrShutdownLibrary() {}
bool NrCompiledIn() { return false; }
std::string NrRuntimeDir() { return {}; }
bool NrRuntimePresent() { return false; }
std::string NrStatus() { return "This build has no DLSS Neural Rendering backend."; }

struct NeuralRender::Impl {};
NeuralRender::NeuralRender() = default;
NeuralRender::~NeuralRender() = default;
bool NeuralRender::Init(int, int, int, GpuStream, std::string* err) {
  if (err) *err = NrStatus();
  return false;
}
void NeuralRender::Shutdown() {}
bool NeuralRender::Ready() const { return false; }
bool NeuralRender::Run(const GpuImage&, GpuImage&, const NrParams&, bool) { return false; }
