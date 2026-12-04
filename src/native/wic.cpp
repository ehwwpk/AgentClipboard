#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <wincodec.h>
#include <wrl/client.h>
#include <algorithm>
#include <memory>
#include <new>

using Microsoft::WRL::ComPtr;
#define CHECK_HR(call) do { HRESULT result = (call); if (FAILED(result)) return result; } while (false)

namespace {
struct Apartment {
    HRESULT result = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
    ~Apartment() { if (SUCCEEDED(result)) CoUninitialize(); }
};

HRESULT factory_for(const Apartment& apartment, IWICImagingFactory** factory) {
    if (FAILED(apartment.result) && apartment.result != RPC_E_CHANGED_MODE) return apartment.result;
    return CoCreateInstance(CLSID_WICImagingFactory, nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(factory));
}
}

// A null destination validates the entire bounded PNG in strips without retaining a surface.
extern "C" __declspec(dllexport) HRESULT ac_decode_png(BYTE* png, UINT length,
    UINT width, UINT height, UINT targetWidth, UINT targetHeight, BYTE* output, UINT capacity) {
    Apartment apartment;
    ComPtr<IWICImagingFactory> factory;
    CHECK_HR(factory_for(apartment, &factory));
    ComPtr<IWICStream> stream;
    CHECK_HR(factory->CreateStream(&stream));
    CHECK_HR(stream->InitializeFromMemory(png, length));
    ComPtr<IWICBitmapDecoder> decoder;
    CHECK_HR(CoCreateInstance(CLSID_WICPngDecoder, nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&decoder)));
    CHECK_HR(decoder->Initialize(stream.Get(), WICDecodeMetadataCacheOnDemand));
    ComPtr<IWICBitmapFrameDecode> frame;
    CHECK_HR(decoder->GetFrame(0, &frame));
    UINT actualWidth, actualHeight;
    CHECK_HR(frame->GetSize(&actualWidth, &actualHeight));
    if (width != actualWidth || height != actualHeight || !targetWidth || !targetHeight ||
        targetWidth > width || targetHeight > height || UINT64(targetWidth) * targetHeight > INT_MAX / 4)
        return E_INVALIDARG;
    ComPtr<IWICBitmapScaler> scaler;
    IWICBitmapSource* source = frame.Get();
    if (targetWidth != width || targetHeight != height) {
        CHECK_HR(factory->CreateBitmapScaler(&scaler));
        CHECK_HR(scaler->Initialize(source, targetWidth, targetHeight, WICBitmapInterpolationModeFant));
        source = scaler.Get();
    }
    ComPtr<IWICFormatConverter> converter;
    CHECK_HR(factory->CreateFormatConverter(&converter));
    CHECK_HR(converter->Initialize(source, GUID_WICPixelFormat32bppBGRA, WICBitmapDitherTypeNone,
        nullptr, 0.0, WICBitmapPaletteTypeCustom));
    const UINT stride = targetWidth * 4;
    if (output) {
        if (capacity < stride * targetHeight) return E_INVALIDARG;
        return converter->CopyPixels(nullptr, stride, capacity, output);
    }
    const UINT lines = std::clamp((1u << 20) / stride, 1u, targetHeight);
    std::unique_ptr<BYTE[]> strip(new(std::nothrow) BYTE[stride * lines]);
    if (!strip) return E_OUTOFMEMORY;
    for (UINT y = 0; y < targetHeight; y += lines) {
        WICRect rect{0, static_cast<INT>(y), static_cast<INT>(targetWidth),
            static_cast<INT>(std::min(lines, targetHeight - y))};
        CHECK_HR(converter->CopyPixels(&rect, stride, stride * lines, strip.get()));
    }
    return S_OK;
}

extern "C" __declspec(dllexport) HRESULT ac_encode_png(BYTE* pixels, UINT length, UINT width,
    UINT height, BYTE* output, UINT capacity, UINT* written) {
    if (!pixels || !output || !written || !width || !height ||
        UINT64(width) * height > UINT_MAX / 4 || length != width * height * 4) return E_INVALIDARG;
    Apartment apartment;
    ComPtr<IWICImagingFactory> factory;
    CHECK_HR(factory_for(apartment, &factory));
    ComPtr<IWICStream> stream;
    CHECK_HR(factory->CreateStream(&stream));
    CHECK_HR(stream->InitializeFromMemory(output, capacity));
    ComPtr<IWICBitmapEncoder> encoder;
    CHECK_HR(CoCreateInstance(CLSID_WICPngEncoder, nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&encoder)));
    CHECK_HR(encoder->Initialize(stream.Get(), WICBitmapEncoderNoCache));
    ComPtr<IWICBitmapFrameEncode> frame;
    CHECK_HR(encoder->CreateNewFrame(&frame, nullptr));
    CHECK_HR(frame->Initialize(nullptr));
    CHECK_HR(frame->SetSize(width, height));
    WICPixelFormatGUID format = GUID_WICPixelFormat32bppBGRA;
    CHECK_HR(frame->SetPixelFormat(&format));
    if (format != GUID_WICPixelFormat32bppBGRA) return WINCODEC_ERR_UNSUPPORTEDPIXELFORMAT;
    CHECK_HR(frame->WritePixels(height, width * 4, length, pixels));
    CHECK_HR(frame->Commit());
    CHECK_HR(encoder->Commit());
    ULARGE_INTEGER position{};
    CHECK_HR(stream->Seek({}, STREAM_SEEK_CUR, &position));
    if (!position.QuadPart || position.QuadPart > capacity) return STG_E_MEDIUMFULL;
    *written = position.LowPart;
    return S_OK;
}
