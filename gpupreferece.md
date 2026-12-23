# GPU & VRAM Reference for BiRefNet + BEN2 Background Removal

This guide summarizes the VRAM requirements, expected inference times, recommended GPUs with Indian retail pricing (INR), and optimization notes for running the **BiRefNet + BEN2** pipeline in `testing-in-app`.

---

## 1. Why 4 GB VRAM Is Bottlenecked

Observed benchmark on **NVIDIA GeForce RTX 3050 4 GB (Laptop GPU)** via DirectML (`BiRefNet HR Matting 2048px FP16` + `BEN2 Base 1024px` + `Refine Edge Colors`):
- **Total Time**: `71.73s` (`BiRefNet 57.33s + BEN2 12.62s + Refine 1.39s`)

Reasons:
1. **2048×2048 Activation Memory**: `birefnet_hr_matting_fp16.onnx` (471 MB weights) allocates intermediate decoder tensors that exceed 4 GB VRAM, causing Windows WDDM to spill buffers into shared system RAM over PCIe.
2. **Single-Session Swapping**: To avoid `8007000E` out-of-memory errors on 4 GB VRAM, `BackgroundRemovalService.cs` disposes and reloads each ONNX `InferenceSession` between BiRefNet and BEN2 on every run.
3. **FP32 OOM**: Full FP32 `2048×2048` BiRefNet HR Matting requests >3.2 GB for a single `Resize` tensor and fails on 4 GB GPUs.

---

## 2. Recommended VRAM Tiers & GPUs (India Retail Prices in INR)

| Tier | VRAM | Recommended GPU(s) | Approx. Price (INR) | Expected Speed & Notes |
|---|---|---|---|---|
| **Least Required** *(Minimum)* | **6–8 GB** | **RTX 3050 8 GB**<br>**RTX 4060 8 GB** *(much faster compute)* | **₹21,000 – ₹25,000** *(RTX 3050 8GB)*<br>**₹28,000 – ₹33,000** *(RTX 4060 8GB)* | Fits `2048px` FP16 in dedicated VRAM without system-RAM spill (loading one session at a time). `1024px General + BEN2`: ~5–10s; `2048px HR + BEN2`: ~15–25s under DirectML. |
| **Mid-Range Sweet Spot** *(Cheapest for Best Result)* | **12–16 GB** | **Intel Arc B580 12 GB** *(DirectML)*<br>**AMD RX 7600 XT 16 GB** *(DirectML)*<br>**RTX 4060 Ti 16 GB** *(DirectML / CUDA)*<br>**RTX 3060 12 GB** *(DirectML / CUDA)* | **₹28,900 – ₹38,000** *(Arc B580 12GB)*<br>**₹34,000 – ₹41,000** *(RX 7600 XT 16GB)*<br>**₹43,500 – ₹52,400** *(RTX 4060 Ti 16GB)*<br>**₹45,000 – ₹53,000** *(RTX 3060 12GB)* | Fits **both** `BiRefNet HR (2048px)` and `BEN2` simultaneously in VRAM without unloading sessions. Best price-to-VRAM for DirectML is **Arc B580 12 GB** (~₹29k); best NVIDIA all-rounder is **RTX 4060 Ti 16 GB** (~₹44k–₹52k). |
| **Best Setup** *(Zero Compromises)* | **16 GB+** | **RTX 4060 Ti 16 GB** or **RTX 5060 Ti 16 GB** + **32 GB System RAM** | **₹43,500 – ₹52,400** *(RTX 4060 Ti 16GB)*<br>**₹62,000 – ₹70,000** *(RTX 5060 Ti 16GB)* | Handles FP16 and FP32 models, keeps multiple ONNX sessions cached in VRAM, and runs batch folder processing smoothly without RAM/VRAM pressure. |

> *Note: Retail prices reflect typical listings on Indian PC hardware stores (MDComputers, Vedant Computers, etc.) and fluctuate with stock and partner card variants.*

---

## 3. How to Hit Under 10 Seconds (`BiRefNet HR 2048px + BEN2`)

1. **Use ≥12 GB VRAM and Cache Both Sessions**:
   - Currently `BackgroundRemovalService.GetOrLoadSession` keeps only one `InferenceSession` loaded at a time for 4 GB VRAM safety.
   - On 12–16 GB GPUs, cache both `BiRefNet` and `BEN2` sessions simultaneously so every image skips model reload and DirectML graph compilation overhead.
2. **Switch NVIDIA GPUs from DirectML to CUDA** *(optional, NVIDIA-only)*:
   - DirectML works across NVIDIA, AMD, and Intel GPUs, but **`Microsoft.ML.OnnxRuntime.Gpu` (`CUDAExecutionProvider`)** executes Swin-transformer / BiRefNet ops substantially faster than DirectML—typically bringing `2048px HR + BEN2` down to **~3–7 seconds** on an **RTX 4060 Ti 16 GB**.
3. **Current 4 GB GPU Tip**:
   - Using **`BiRefNet General (1024px) + BEN2`** processes 4× fewer pixels than `2048×2048`, making cutouts much faster (~20s vs ~72s on 4 GB VRAM) while preserving strong accuracy.
