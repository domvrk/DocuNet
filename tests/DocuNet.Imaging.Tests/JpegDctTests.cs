using System.Runtime.InteropServices;
using DocuNet.Imaging.Jpeg;
using Xunit;

namespace DocuNet.Imaging.Tests;

/// <summary>The vector DCT must match the scalar reference bit for bit, so output never depends on the CPU.</summary>
public sealed class JpegDctTests
{
    private const int RandomBlocks = 5000;
    private const int Stride = 11;
    private const byte Untouched = 0xA5;

    [Fact]
    public void Inverse_Vector_Matches_Scalar_On_Random_Blocks()
    {
        Random random = new(1234);
        int[] block = new int[64];
        int[] magnitudes = [2, 50, 300, 2048, 40000, 8_000_000];

        for (int i = 0; i < RandomBlocks; i++)
        {
            int magnitude = magnitudes[i % magnitudes.Length];
            int count = random.Next(1, 65);
            Array.Clear(block);
            for (int k = 0; k < count; k++)
            {
                block[random.Next(64)] = random.Next(-magnitude, magnitude + 1);
            }

            AssertInverseMatches(block);
        }
    }

    [Fact]
    public void Inverse_Vector_Matches_Scalar_On_Single_Coefficients_And_Extremes()
    {
        int[] values = [1, -1, 4, -4, 1023, -1024, 32767, -32768, int.MaxValue, int.MinValue];
        foreach (int value in values)
        {
            for (int position = 0; position < 64; position++)
            {
                int[] block = new int[64];
                block[position] = value;
                AssertInverseMatches(block);
            }

            int[] uniform = new int[64];
            Array.Fill(uniform, value);
            AssertInverseMatches(uniform);
        }

        AssertInverseMatches(new int[64]);
    }

    [Fact]
    public void Inverse_Vector_Matches_Scalar_Across_The_Dc_Range()
    {
        // Sweeps every output level, both clamps and the exact .5 rounding boundaries.
        for (int dc = -1200; dc <= 1200; dc++)
        {
            int[] block = new int[64];
            block[0] = dc;
            AssertInverseMatches(block);
        }
    }

    [Fact]
    public void Forward_Vector_Matches_Scalar_On_Random_Blocks()
    {
        Random random = new(5678);
        float[] block = new float[64];

        for (int i = 0; i < RandomBlocks; i++)
        {
            for (int k = 0; k < 64; k++)
            {
                block[k] = (i % 3) switch
                {
                    0 => random.Next(256) - 128f,
                    1 => (random.NextSingle() * 256f) - 128f,
                    _ => random.Next(2) == 0 ? -128f : 127f,
                };
            }

            AssertForwardMatches(block);
        }
    }

    [Fact]
    public void Forward_Vector_Matches_Scalar_On_Impulses_And_Flat_Blocks()
    {
        foreach (float value in new[] { 0f, -0f, 1f, -1f, 0.5f, 127f, -128f, float.Epsilon })
        {
            for (int position = 0; position < 64; position++)
            {
                float[] block = new float[64];
                block[position] = value;
                AssertForwardMatches(block);
            }

            float[] flat = new float[64];
            Array.Fill(flat, value);
            AssertForwardMatches(flat);
        }
    }

    private static void AssertInverseMatches(int[] block)
    {
        byte[] scalar = NewOutput();
        byte[] vector = NewOutput();
        byte[] dispatched = NewOutput();

        JpegDct.InverseScalar(block, scalar, Stride);
        JpegDct.InverseVector256(block, vector, Stride);
        JpegDct.Inverse(block, dispatched, Stride);

        // Whole buffers, so a write into the padding between rows fails too.
        Assert.Equal(scalar, vector);
        if (block.AsSpan(1).ContainsAnyExcept(0))
        {
            // DC-only blocks take a separate closed-form shortcut in Inverse.
            Assert.Equal(scalar, dispatched);
        }
    }

    private static void AssertForwardMatches(float[] block)
    {
        float[] scalar = new float[64];
        float[] vector = new float[64];
        float[] dispatched = new float[64];

        JpegDct.ForwardScalar(block, scalar);
        JpegDct.ForwardVector256(block, vector);
        JpegDct.Forward(block, dispatched);

        // Compare raw bits: float equality would accept -0 for +0.
        Assert.Equal(Bits(scalar), Bits(vector));
        Assert.Equal(Bits(scalar), Bits(dispatched));
    }

    private static int[] Bits(float[] values) => MemoryMarshal.Cast<float, int>(values).ToArray();

    private static byte[] NewOutput()
    {
        byte[] output = new byte[(7 * Stride) + 8];
        Array.Fill(output, Untouched);
        return output;
    }
}
