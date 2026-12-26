using System.Runtime.Intrinsics;

namespace DocuNet.Imaging.Webp;

/// <summary>Decides whether a VP8 frame is decoded with the vector or with the scalar routines. Both give the same result.</summary>
internal static class Vp8Simd
{
    /// <summary>
    /// Macroblocks decoded by a process before it uses vectors. Compiling the vector routines takes longer than a small
    /// image does, so a program that decodes only a few of those is faster without them.
    /// </summary>
    internal const int WarmUpMacroblocks = 512;

    private static int s_macroblocks;

    public static bool IsSupported => Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian;

    /// <summary>True when the next frame, of <paramref name="macroblocks"/> macroblocks, is worth the vector routines.</summary>
    public static bool ShouldUse(int macroblocks) =>
        IsSupported && (Volatile.Read(ref s_macroblocks) >= WarmUpMacroblocks || Interlocked.Add(ref s_macroblocks, macroblocks) >= WarmUpMacroblocks);
}
