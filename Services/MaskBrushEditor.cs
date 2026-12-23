using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading.Tasks;
using Microsoft.UI.Xaml.Media.Imaging;
using testing_in_app.Models;

namespace testing_in_app.Services
{
    public enum MaskBrushAction
    {
        Add,
        Remove
    }

    /// <summary>
    /// High-speed, non-destructive full-resolution mask brush editor.
    /// Parallelizes capsule-segment rasterization and uploads only dirty scanlines
    /// to WriteableBitmap.PixelBuffer for smooth 60fps painting.
    /// </summary>
    public sealed class MaskBrushEditor
    {
        private const int MaxUndoSteps = 15;

        private readonly byte[] _sourceStraightBgra;
        private readonly byte[] _originalAlphaMask;
        private readonly byte[] _workingAlpha;
        private readonly byte[] _workingStraightBgra;
        private readonly byte[] _premulBuffer;
        private readonly Stack<byte[]> _undoStack = new();

        public int Width { get; }
        public int Height { get; }
        public WriteableBitmap LivePreviewBitmap { get; }
        public bool CanUndo => _undoStack.Count > 0;

        public MaskBrushEditor(BackgroundRemovalResult result)
        {
            Width = result.Width;
            Height = result.Height;
            _sourceStraightBgra = result.SourceBgraStraightPixels;
            _originalAlphaMask = result.OriginalAlphaMask;
            _workingAlpha = (byte[])result.AlphaMask.Clone();
            _workingStraightBgra = (byte[])result.BgraStraightPixels.Clone();
            _premulBuffer = new byte[Width * Height * 4];

            LivePreviewBitmap = new WriteableBitmap(Width, Height);
            SyncFullPremulBuffer();
            PushPremulRowsToBitmap(0, Height - 1);
        }

        public void BeginStroke()
        {
            _undoStack.Push((byte[])_workingAlpha.Clone());
            if (_undoStack.Count > MaxUndoSteps)
            {
                var items = _undoStack.ToArray();
                _undoStack.Clear();
                for (int i = MaxUndoSteps - 1; i >= 0; i--)
                {
                    _undoStack.Push(items[i]);
                }
            }
        }

        public void PaintStrokeSegment(
            double x0,
            double y0,
            double x1,
            double y1,
            double radiusPx,
            double hardness,
            MaskBrushAction action)
        {
            if (radiusPx <= 0.25)
                return;

            int minX = Math.Clamp((int)Math.Floor(Math.Min(x0, x1) - radiusPx - 1), 0, Width - 1);
            int maxX = Math.Clamp((int)Math.Ceiling(Math.Max(x0, x1) + radiusPx + 1), 0, Width - 1);
            int minY = Math.Clamp((int)Math.Floor(Math.Min(y0, y1) - radiusPx - 1), 0, Height - 1);
            int maxY = Math.Clamp((int)Math.Ceiling(Math.Max(y0, y1) + radiusPx + 1), 0, Height - 1);

            double dx = x1 - x0;
            double dy = y1 - y0;
            double segLenSq = dx * dx + dy * dy;
            double rSq = radiusPx * radiusPx;
            double innerR = radiusPx * Math.Clamp(hardness, 0.05, 0.99);
            double featherSpan = Math.Max(0.001, radiusPx - innerR);
            bool isAdd = action == MaskBrushAction.Add;

            int changedFlag = 0;

            void ProcessRow(int y)
            {
                int rowOffset = y * Width;
                bool rowChanged = false;

                for (int x = minX; x <= maxX; x++)
                {
                    double distSq;
                    if (segLenSq < 1e-6)
                    {
                        double ex = x - x0;
                        double ey = y - y0;
                        distSq = ex * ex + ey * ey;
                    }
                    else
                    {
                        double t = Math.Clamp(((x - x0) * dx + (y - y0) * dy) / segLenSq, 0.0, 1.0);
                        double projX = x0 + t * dx;
                        double projY = y0 + t * dy;
                        double ex = x - projX;
                        double ey = y - projY;
                        distSq = ex * ex + ey * ey;
                    }

                    if (distSq >= rSq)
                        continue;

                    double dist = Math.Sqrt(distSq);
                    float strength;
                    if (dist <= innerR)
                    {
                        strength = 1f;
                    }
                    else
                    {
                        float u = (float)((dist - innerR) / featherSpan);
                        strength = 1f - (u * u * (3f - 2f * u));
                    }

                    int idx = rowOffset + x;
                    byte oldAlpha = _workingAlpha[idx];
                    byte newAlpha;

                    if (isAdd)
                    {
                        byte target = (byte)Math.Clamp((int)MathF.Round(strength * 255f), 0, 255);
                        if (target <= oldAlpha)
                            continue;
                        newAlpha = target;
                    }
                    else
                    {
                        byte target = (byte)Math.Clamp((int)MathF.Round((1f - strength) * 255f), 0, 255);
                        if (target >= oldAlpha)
                            continue;
                        newAlpha = target;
                    }

                    _workingAlpha[idx] = newAlpha;
                    rowChanged = true;

                    int p = idx * 4;
                    if (newAlpha == 0)
                    {
                        _workingStraightBgra[p] = 0;
                        _workingStraightBgra[p + 1] = 0;
                        _workingStraightBgra[p + 2] = 0;
                        _workingStraightBgra[p + 3] = 0;

                        _premulBuffer[p] = 0;
                        _premulBuffer[p + 1] = 0;
                        _premulBuffer[p + 2] = 0;
                        _premulBuffer[p + 3] = 0;
                    }
                    else
                    {
                        if (isAdd)
                        {
                            _workingStraightBgra[p] = _sourceStraightBgra[p];
                            _workingStraightBgra[p + 1] = _sourceStraightBgra[p + 1];
                            _workingStraightBgra[p + 2] = _sourceStraightBgra[p + 2];
                        }
                        _workingStraightBgra[p + 3] = newAlpha;

                        if (newAlpha == 255)
                        {
                            _premulBuffer[p] = _workingStraightBgra[p];
                            _premulBuffer[p + 1] = _workingStraightBgra[p + 1];
                            _premulBuffer[p + 2] = _workingStraightBgra[p + 2];
                            _premulBuffer[p + 3] = 255;
                        }
                        else
                        {
                            float af = newAlpha / 255f;
                            _premulBuffer[p] = (byte)(_workingStraightBgra[p] * af);
                            _premulBuffer[p + 1] = (byte)(_workingStraightBgra[p + 1] * af);
                            _premulBuffer[p + 2] = (byte)(_workingStraightBgra[p + 2] * af);
                            _premulBuffer[p + 3] = newAlpha;
                        }
                    }
                }

                if (rowChanged)
                    System.Threading.Volatile.Write(ref changedFlag, 1);
            }

            if (maxY - minY >= 16)
            {
                Parallel.For(minY, maxY + 1, ProcessRow);
            }
            else
            {
                for (int y = minY; y <= maxY; y++)
                    ProcessRow(y);
            }

            if (changedFlag != 0)
            {
                // Upload only the modified horizontal scanline band instead of the entire 4K bitmap
                PushPremulRowsToBitmap(minY, maxY);
            }
        }

        public bool Undo()
        {
            if (_undoStack.Count == 0)
                return false;

            var prev = _undoStack.Pop();
            Array.Copy(prev, _workingAlpha, prev.Length);
            RebuildWorkingPixelsFromAlpha();
            PushPremulRowsToBitmap(0, Height - 1);
            return true;
        }

        public void ResetToOriginalMask()
        {
            _undoStack.Push((byte[])_workingAlpha.Clone());
            Array.Copy(_originalAlphaMask, _workingAlpha, _originalAlphaMask.Length);
            RebuildWorkingPixelsFromAlpha();
            PushPremulRowsToBitmap(0, Height - 1);
        }

        public async Task<BackgroundRemovalResult> CommitToResultAsync(BackgroundRemovalResult previous)
        {
            var straightCopy = (byte[])_workingStraightBgra.Clone();
            var alphaCopy = (byte[])_workingAlpha.Clone();

            var previewBmp = BackgroundRemovalService.CreatePremultipliedSoftwareBitmap(straightCopy, Width, Height);
            var previewSource = new SoftwareBitmapSource();
            await previewSource.SetBitmapAsync(previewBmp);

            return previous with
            {
                BgraStraightPixels = straightCopy,
                AlphaMask = alphaCopy,
                PreviewSource = previewSource
            };
        }

        private void RebuildWorkingPixelsFromAlpha()
        {
            int count = Width * Height;
            Parallel.For(0, count, i =>
            {
                byte a = _workingAlpha[i];
                int p = i * 4;
                if (a == 0)
                {
                    _workingStraightBgra[p] = 0;
                    _workingStraightBgra[p + 1] = 0;
                    _workingStraightBgra[p + 2] = 0;
                    _workingStraightBgra[p + 3] = 0;

                    _premulBuffer[p] = 0;
                    _premulBuffer[p + 1] = 0;
                    _premulBuffer[p + 2] = 0;
                    _premulBuffer[p + 3] = 0;
                }
                else
                {
                    _workingStraightBgra[p] = _sourceStraightBgra[p];
                    _workingStraightBgra[p + 1] = _sourceStraightBgra[p + 1];
                    _workingStraightBgra[p + 2] = _sourceStraightBgra[p + 2];
                    _workingStraightBgra[p + 3] = a;

                    if (a == 255)
                    {
                        _premulBuffer[p] = _sourceStraightBgra[p];
                        _premulBuffer[p + 1] = _sourceStraightBgra[p + 1];
                        _premulBuffer[p + 2] = _sourceStraightBgra[p + 2];
                        _premulBuffer[p + 3] = 255;
                    }
                    else
                    {
                        float af = a / 255f;
                        _premulBuffer[p] = (byte)(_sourceStraightBgra[p] * af);
                        _premulBuffer[p + 1] = (byte)(_sourceStraightBgra[p + 1] * af);
                        _premulBuffer[p + 2] = (byte)(_sourceStraightBgra[p + 2] * af);
                        _premulBuffer[p + 3] = a;
                    }
                }
            });
        }

        private void SyncFullPremulBuffer()
        {
            int count = Width * Height;
            Parallel.For(0, count, i =>
            {
                int p = i * 4;
                byte a = _workingStraightBgra[p + 3];
                if (a == 0)
                {
                    _premulBuffer[p] = 0;
                    _premulBuffer[p + 1] = 0;
                    _premulBuffer[p + 2] = 0;
                    _premulBuffer[p + 3] = 0;
                }
                else if (a == 255)
                {
                    _premulBuffer[p] = _workingStraightBgra[p];
                    _premulBuffer[p + 1] = _workingStraightBgra[p + 1];
                    _premulBuffer[p + 2] = _workingStraightBgra[p + 2];
                    _premulBuffer[p + 3] = 255;
                }
                else
                {
                    float af = a / 255f;
                    _premulBuffer[p] = (byte)(_workingStraightBgra[p] * af);
                    _premulBuffer[p + 1] = (byte)(_workingStraightBgra[p + 1] * af);
                    _premulBuffer[p + 2] = (byte)(_workingStraightBgra[p + 2] * af);
                    _premulBuffer[p + 3] = a;
                }
            });
        }

        private void PushPremulRowsToBitmap(int minY, int maxY)
        {
            minY = Math.Clamp(minY, 0, Height - 1);
            maxY = Math.Clamp(maxY, minY, Height - 1);
            int rowBytes = Width * 4;
            int offset = minY * rowBytes;
            int count = (maxY - minY + 1) * rowBytes;

            using var stream = LivePreviewBitmap.PixelBuffer.AsStream();
            stream.Position = offset;
            stream.Write(_premulBuffer, offset, count);
            LivePreviewBitmap.Invalidate();
        }
    }
}
