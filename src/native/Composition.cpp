// Optional Windows x64 presenter. Device creation may run before the UI thread
// acquires the renderer. Only the window owner touches the DComp visual tree.
// The host owns the HWND and decides when to reveal, move or dismiss it.
#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <d3d11.h>
#include <dxgi1_2.h>
#include <dcomp.h>
#include <wrl/client.h>
#include <cstdint>
#include <cstring>
#include <limits>
#include <memory>
#include <unordered_map>
#include <vector>

namespace {
using Microsoft::WRL::ComPtr;
using Id = std::uint64_t;
constexpr auto Format = DXGI_FORMAT_B8G8R8A8_UNORM;

struct Tile {
    ComPtr<IDCompositionVisual> visual;
    ComPtr<IDCompositionSurface> surface;
    int x = 0, y = 0, width = 0, height = 0;
    bool seen = false;
};

struct Renderer {
    ComPtr<ID3D11Device> gpu;
    ComPtr<ID3D11DeviceContext> context;
    ComPtr<IDCompositionDevice> device;
    ComPtr<IDCompositionTarget> target;
    ComPtr<IDCompositionVisual> root, content;
    Tile tint;
    std::unordered_map<Id, Tile> tiles;
    std::vector<Id> order, submitted;
    int width = 0, height = 0;
    std::uint32_t color = 0;
    bool drawing = false, resized = false, uploaded = false;

    bool Prepare() {
        return SUCCEEDED(D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr,
                D3D11_CREATE_DEVICE_BGRA_SUPPORT, nullptr, 0, D3D11_SDK_VERSION,
                &gpu, nullptr, &context));
    }

    bool Attach(HWND window) {
        DWORD owner = 0;
        if (!gpu || device || !window || GetWindowThreadProcessId(window, &owner) != GetCurrentThreadId()
            || owner != GetCurrentProcessId()) return false;
        ComPtr<IDXGIDevice> adapter;
        if (FAILED(gpu.As(&adapter)) ||
            FAILED(DCompositionCreateDevice(adapter.Get(), IID_PPV_ARGS(&device))) ||
            FAILED(device->CreateTargetForHwnd(window, TRUE, &target)) ||
            FAILED(device->CreateVisual(&root)) ||
            FAILED(device->CreateVisual(&content)) ||
            FAILED(device->CreateVisual(&tint.visual)) ||
            FAILED(root->AddVisual(content.Get(), FALSE, nullptr)) ||
            FAILED(root->AddVisual(tint.visual.Get(), TRUE, nullptr)) ||
            FAILED(tint.visual->SetBitmapInterpolationMode(DCOMPOSITION_BITMAP_INTERPOLATION_MODE_NEAREST_NEIGHBOR)) ||
            FAILED(target->SetRoot(root.Get()))) return false;
        // The initial tree is empty. No frame is committed until it is complete.
        return true;
    }

    ~Renderer() {
        if (target && device) {
            target->SetRoot(nullptr);
            device->Commit();
        }
    }

    bool Begin(int w, int h) {
        if (drawing || w < 1 || h < 1 || FAILED(gpu->GetDeviceRemovedReason())) return false;
        resized = width != w || height != h;
        width = w;
        height = h;
        submitted.clear();
        drawing = true;
        return true;
    }

    // The returned allocation may be an atlas or a subresource. Never write
    // beyond the requested rectangle at the offset returned by BeginDraw.
    bool Copy(IDXGISurface* dst, POINT offset, UINT w, UINT h, const void* p, UINT pitch) {
        if (offset.x < 0 || offset.y < 0) return false;
        DXGI_SURFACE_DESC desc{};
        if (FAILED(dst->GetDesc(&desc)) || desc.Format != Format ||
            static_cast<UINT>(offset.x) + w > desc.Width ||
            static_cast<UINT>(offset.y) + h > desc.Height) return false;
        ComPtr<ID3D11Texture2D> texture;
        UINT index = 0;
        if (FAILED(dst->QueryInterface(IID_PPV_ARGS(&texture)))) {
            ComPtr<IDXGISurface2> surface;
            if (FAILED(dst->QueryInterface(IID_PPV_ARGS(&surface))) ||
                FAILED(surface->GetResource(IID_PPV_ARGS(&texture), &index))) return false;
        }
        const auto x = static_cast<UINT>(offset.x);
        const auto y = static_cast<UINT>(offset.y);
        const D3D11_BOX region{x, y, 0, x + w, y + h, 1};
        context->UpdateSubresource(texture.Get(), index, &region, p, pitch, 0);
        uploaded = true;
        return true;
    }

    bool Upload(Tile& t, int w, int h, const void* pixels, int stride) {
        if (!pixels || !stride || stride == (std::numeric_limits<int>::min)()) return false;
        const int row = w * 4;
        if (stride > -row && stride < row) return false;
        std::vector<unsigned char> topDown;
        if (stride < 0) {
            topDown.resize(static_cast<size_t>(row) * h);
            for (int y = 0; y < h; ++y)
                std::memcpy(topDown.data() + static_cast<size_t>(y) * row,
                    static_cast<const unsigned char*>(pixels) + static_cast<ptrdiff_t>(y) * stride, row);
            pixels = topDown.data();
            stride = row;
        }
        const bool changed = !t.surface || t.width != w || t.height != h;
        if (changed) {
            t.surface.Reset();
            if (FAILED(device->CreateSurface(w, h, Format, DXGI_ALPHA_MODE_PREMULTIPLIED, &t.surface))) return false;
        }
        ComPtr<IDXGISurface> dst;
        POINT offset{};
        if (FAILED(t.surface->BeginDraw(nullptr, IID_PPV_ARGS(&dst), &offset))) return false;
        const bool copied = Copy(dst.Get(), offset, w, h, pixels, stride);
        dst.Reset();
        if (FAILED(t.surface->EndDraw()) || !copied) return false;
        if (changed && FAILED(t.visual->SetContent(t.surface.Get()))) return false;
        t.width = w;
        t.height = h;
        return true;
    }

    bool Submit(Id id, int x, int y, int w, int h, const void* pixels, int stride) {
        if (!drawing || submitted.size() >= 512 || w < 1 || h < 1 ||
            w > 16384 || h > 16384 || static_cast<Id>(w) * h > 17000000) return false;
        auto& t = tiles[id];
        if (t.seen) return false;
        if (!t.visual && FAILED(device->CreateVisual(&t.visual))) return false;
        if (!id || !t.surface) {
            if (!Upload(t, w, h, pixels, stride)) return false;
        } else if (t.width != w || t.height != h) return false;
        if (t.x != x && FAILED(t.visual->SetOffsetX(static_cast<float>(x)))) return false;
        if (t.y != y && FAILED(t.visual->SetOffsetY(static_cast<float>(y)))) return false;
        t.x = x;
        t.y = y;
        t.seen = true;
        submitted.push_back(id);
        return true;
    }

    bool Veil(std::uint32_t argb) {
        if (argb != color) {
            const auto alpha = argb >> 24;
            std::uint32_t pixel = alpha << 24;
            for (int shift = 0; shift < 24; shift += 8)
                pixel |= ((((argb >> shift) & 255) * alpha + 127) / 255) << shift;
            if (!Upload(tint, 1, 1, &pixel, 4)) return false;
            color = argb;
        }
        if (!resized) return true;
        D2D_MATRIX_3X2_F scale{};
        scale._11 = static_cast<float>(width);
        scale._22 = static_cast<float>(height);
        return SUCCEEDED(tint.visual->SetTransform(scale));
    }

    bool End(std::uint32_t argb) {
        if (!drawing || !Veil(argb)) return false;
        if (submitted != order) {
            // Same labels moving together do not rebuild the visual tree.
            if (FAILED(content->RemoveAllVisuals())) return false;
            for (auto id : submitted)
                if (FAILED(content->AddVisual(tiles.at(id).visual.Get(), TRUE, nullptr))) return false;
            order.swap(submitted);
        }
        for (auto it = tiles.begin(); it != tiles.end();) {
            if (!it->second.seen) it = tiles.erase(it);
            else { it->second.seen = false; ++it; }
        }
        if (uploaded) context->Flush();
        uploaded = drawing = false;
        return SUCCEEDED(device->Commit()) && SUCCEEDED(gpu->GetDeviceRemovedReason());
    }

    bool Clear() {
        drawing = uploaded = false;
        tiles.clear();
        order.clear();
        submitted.clear();
        tint.surface.Reset();
        color = 0;
        if (FAILED(content->RemoveAllVisuals()) || FAILED(tint.visual->SetContent(nullptr)) ||
            FAILED(device->Commit())) return false;
        return SUCCEEDED(device->WaitForCommitCompletion());
    }
};
}

// All int returns use 1 for success. Dispose on failure, including device loss.
#define EXPORT extern "C" __declspec(dllexport)
EXPORT Renderer* __cdecl LensPrepare() noexcept {
    try {
        auto r = std::make_unique<Renderer>();
        return r->Prepare() ? r.release() : nullptr;
    } catch (...) { return nullptr; }
}
EXPORT int __cdecl LensAttach(Renderer* r, HWND hwnd) noexcept {
    try { return r && r->Attach(hwnd); } catch (...) { return 0; }
}
EXPORT int __cdecl LensBegin(Renderer* r, int width, int height) noexcept {
    try { return r && r->Begin(width, height); } catch (...) { return 0; }
}
EXPORT int __cdecl LensTile(Renderer* r, Id id, int x, int y, int w, int h,
                            const void* pixels, int stride) noexcept {
    try { return r && r->Submit(id, x, y, w, h, pixels, stride); } catch (...) { return 0; }
}
EXPORT int __cdecl LensEnd(Renderer* r, std::uint32_t argb) noexcept {
    try { return r && r->End(argb); } catch (...) { return 0; }
}
EXPORT int __cdecl LensClear(Renderer* r) noexcept {
    try { return r && r->Clear(); } catch (...) { return 0; }
}
// Used only for sampling pixels in the DWM integration test. Production
// scroll frames must never wait for the compositor.
EXPORT int __cdecl LensWaitForCommit(Renderer* r) noexcept {
    try { return r && r->device && SUCCEEDED(r->device->WaitForCommitCompletion()); }
    catch (...) { return 0; }
}
EXPORT void __cdecl LensDispose(Renderer* r) noexcept { delete r; }
