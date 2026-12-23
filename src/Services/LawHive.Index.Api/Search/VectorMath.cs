using System.Numerics;
using System.Runtime.InteropServices;

namespace LawHive.Index.Api.Search;

public static class VectorMath
{
    /// <summary>SIMD dot product. Vectors are L2-normalised at write time so this equals cosine similarity.</summary>
    public static float Dot(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        if (a.Length != b.Length) return 0f;
        var sum = Vector<float>.Zero;
        var width = Vector<float>.Count;
        var i = 0;
        var va = MemoryMarshal.Cast<float, Vector<float>>(a);
        var vb = MemoryMarshal.Cast<float, Vector<float>>(b);
        for (var v = 0; v < va.Length; v++) sum += va[v] * vb[v];
        i = va.Length * width;
        var total = Vector.Dot(sum, Vector<float>.One);
        for (; i < a.Length; i++) total += a[i] * b[i];
        return total;
    }

    public static float[] Normalize(float[] vector)
    {
        double norm = 0;
        foreach (var x in vector) norm += x * x;
        norm = Math.Sqrt(norm);
        if (norm < 1e-12) return vector;
        var result = new float[vector.Length];
        for (var i = 0; i < vector.Length; i++) result[i] = (float)(vector[i] / norm);
        return result;
    }

    public static byte[] ToBytes(float[] vector) => MemoryMarshal.AsBytes(vector.AsSpan()).ToArray();

    public static float[] FromBytes(byte[] bytes) => MemoryMarshal.Cast<byte, float>(bytes).ToArray();
}
