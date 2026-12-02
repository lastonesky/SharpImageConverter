using System;
using System.Collections.Generic;
using System.Linq;

namespace SicBdRate;

/// <summary>率失真曲线上的一个点。</summary>
public readonly record struct RdPoint(double Rate, double Psnr);

/// <summary>
/// Bjontegaard Delta Rate：在**相同 PSNR** 下比较两条率失真曲线的平均码率差。
/// 比「同 q 比体积/PSNR」公平——同 q 并不等于同画质。
/// 实现：在 log10(rate) 域用三次多项式拟合 PSNR，对共同 PSNR 区间做数值积分。
/// </summary>
public static class BdRateCalculator
{
    /// <summary>
    /// 计算 b 相对 a 的 BD-rate（负值表示 b 更省码率）。
    /// 至少 4 个点；PSNR 单调区间不足时抛 <see cref="ArgumentException"/>。
    /// </summary>
    public static double Compute(IReadOnlyList<RdPoint> a, IReadOnlyList<RdPoint> b)
    {
        if (a.Count < 4 || b.Count < 4)
            throw new ArgumentException("每条曲线至少需要 4 个率失真点", nameof(a));

        double[] ax = a.Select(p => Math.Log10(p.Rate)).ToArray();
        double[] ay = a.Select(p => p.Psnr).ToArray();
        double[] bx = b.Select(p => Math.Log10(p.Rate)).ToArray();
        double[] by = b.Select(p => p.Psnr).ToArray();

        double[] ca = FitCubic(ax, ay);
        double[] cb = FitCubic(bx, by);

        double lo = Math.Max(ay.Min(), by.Min());
        double hi = Math.Min(ay.Max(), by.Max());
        if (hi - lo < 0.5)
            throw new ArgumentException("两条曲线的 PSNR 共同区间过窄，无法计算 BD-rate");

        const int steps = 100;
        double h = (hi - lo) / steps;
        double sum = 0;
        for (int i = 0; i <= steps; i++)
        {
            double psnr = lo + i * h;
            double la = Evaluate(ca, psnr);
            double lb = Evaluate(cb, psnr);
            double weight = i == 0 || i == steps ? 1 : (i % 2 == 0 ? 2 : 4);
            sum += weight * (lb - la);
        }
        double avgLogDiff = sum * h / 3.0;
        return (Math.Pow(10, avgLogDiff) - 1) * 100.0;
    }

    /// <summary>用高斯消元最小二乘拟合 y = c0 + c1*x + c2*x² + c3*x³。</summary>
    private static double[] FitCubic(double[] x, double[] y)
    {
        const int degree = 3;
        var matrix = new double[degree + 1, degree + 2];
        for (int k = 0; k < x.Length; k++)
        {
            for (int i = 0; i <= degree; i++)
            {
                double xi = Math.Pow(x[k], i);
                for (int j = 0; j <= degree; j++) matrix[i, j] += xi * Math.Pow(x[k], j);
                matrix[i, degree + 1] += xi * y[k];
            }
        }
        for (int col = 0; col <= degree; col++)
        {
            int pivot = col;
            for (int r = col + 1; r <= degree; r++)
                if (Math.Abs(matrix[r, col]) > Math.Abs(matrix[pivot, col])) pivot = r;
            (matrix[col, col], matrix[pivot, col]) = (matrix[pivot, col], matrix[col, col]);
            for (int j = col; j <= degree + 1; j++)
                (matrix[col, j], matrix[pivot, j]) = (matrix[pivot, j], matrix[col, j]);
            double div = matrix[col, col];
            if (Math.Abs(div) < 1e-15) throw new ArgumentException("率失真点过于集中，拟合失败");
            for (int j = col; j <= degree + 1; j++) matrix[col, j] /= div;
            for (int r = 0; r <= degree; r++)
            {
                if (r == col) continue;
                double factor = matrix[r, col];
                for (int j = col; j <= degree + 1; j++) matrix[r, j] -= factor * matrix[col, j];
            }
        }
        double[] c = new double[degree + 1];
        for (int i = 0; i <= degree; i++) c[i] = matrix[i, degree + 1];
        return c;
    }

    /// <summary>求 f(log10(rate)) = psnr 的反函数 log10(rate)。</summary>
    private static double Evaluate(double[] c, double psnr)
    {
        double lo = -1, hi = 10;
        for (int i = 0; i < 80; i++)
        {
            double mid = (lo + hi) / 2;
            double v = c[0] + c[1] * mid + c[2] * mid * mid + c[3] * mid * mid * mid;
            if (v < psnr) lo = mid; else hi = mid;
        }
        return (lo + hi) / 2;
    }
}
