namespace BdvEngine.Three;

/// <summary>three.js <c>Matrix3</c> (column-major <see cref="elements"/>; <c>set</c> takes row-major arguments).</summary>
public class Matrix3
{
    public readonly double[] elements = { 1, 0, 0, 0, 1, 0, 0, 0, 1 };
    public bool isMatrix3 => true;

    public Matrix3()
    {
    }
    public Matrix3(double n11, double n12, double n13, double n21, double n22, double n23, double n31, double n32, double n33)
        => set(n11, n12, n13, n21, n22, n23, n31, n32, n33);

    public Matrix3 set(double n11, double n12, double n13, double n21, double n22, double n23, double n31, double n32, double n33)
    {
        var te = elements;
        te[0] = n11;
        te[1] = n21;
        te[2] = n31;
        te[3] = n12;
        te[4] = n22;
        te[5] = n32;
        te[6] = n13;
        te[7] = n23;
        te[8] = n33;
        return this;
    }
    public Matrix3 identity() => set(1, 0, 0, 0, 1, 0, 0, 0, 1);
    public Matrix3 copy(Matrix3 m)
    {
        Array.Copy(m.elements, elements, 9);
        return this;
    }
    public Matrix3 extractBasis(Vector3 xAxis, Vector3 yAxis, Vector3 zAxis)
    {
        xAxis.setFromMatrix3Column(this, 0);
        yAxis.setFromMatrix3Column(this, 1);
        zAxis.setFromMatrix3Column(this, 2);
        return this;
    }
    public Matrix3 setFromMatrix4(Matrix4 m)
    {
        var me = m.elements;
        return set(me[0], me[4], me[8], me[1], me[5], me[9], me[2], me[6], me[10]);
    }
    public Matrix3 multiply(Matrix3 m) => multiplyMatrices(this, m);
    public Matrix3 premultiply(Matrix3 m) => multiplyMatrices(m, this);
    public Matrix3 multiplyMatrices(Matrix3 a, Matrix3 b)
    {
        var ae = a.elements;
        var be = b.elements;
        var te = elements;
        double a11 = ae[0], a12 = ae[3], a13 = ae[6], a21 = ae[1], a22 = ae[4], a23 = ae[7], a31 = ae[2], a32 = ae[5], a33 = ae[8];
        double b11 = be[0], b12 = be[3], b13 = be[6], b21 = be[1], b22 = be[4], b23 = be[7], b31 = be[2], b32 = be[5], b33 = be[8];
        te[0] = a11 * b11 + a12 * b21 + a13 * b31;
        te[3] = a11 * b12 + a12 * b22 + a13 * b32;
        te[6] = a11 * b13 + a12 * b23 + a13 * b33;
        te[1] = a21 * b11 + a22 * b21 + a23 * b31;
        te[4] = a21 * b12 + a22 * b22 + a23 * b32;
        te[7] = a21 * b13 + a22 * b23 + a23 * b33;
        te[2] = a31 * b11 + a32 * b21 + a33 * b31;
        te[5] = a31 * b12 + a32 * b22 + a33 * b32;
        te[8] = a31 * b13 + a32 * b23 + a33 * b33;
        return this;
    }
    public Matrix3 multiplyScalar(double s)
    {
        for (int i = 0; i < 9; i++)
            elements[i] *= s;
        return this;
    }
    public double determinant()
    {
        var te = elements;
        double a = te[0], b = te[1], c = te[2], d = te[3], e = te[4], f = te[5], g = te[6], h = te[7], i = te[8];
        return a * e * i - a * f * h - b * d * i + b * f * g + c * d * h - c * e * g;
    }
    public Matrix3 invert()
    {
        var te = elements;
        double n11 = te[0], n21 = te[1], n31 = te[2], n12 = te[3], n22 = te[4], n32 = te[5], n13 = te[6], n23 = te[7], n33 = te[8];
        double t11 = n33 * n22 - n32 * n23, t12 = n32 * n13 - n33 * n12, t13 = n23 * n12 - n22 * n13;
        double det = n11 * t11 + n21 * t12 + n31 * t13;
        if (det == 0)
            return set(0, 0, 0, 0, 0, 0, 0, 0, 0);
        double di = 1 / det;
        te[0] = t11 * di;
        te[1] = (n31 * n23 - n33 * n21) * di;
        te[2] = (n32 * n21 - n31 * n22) * di;
        te[3] = t12 * di;
        te[4] = (n33 * n11 - n31 * n13) * di;
        te[5] = (n31 * n12 - n32 * n11) * di;
        te[6] = t13 * di;
        te[7] = (n21 * n13 - n23 * n11) * di;
        te[8] = (n22 * n11 - n21 * n12) * di;
        return this;
    }
    public Matrix3 transpose()
    {
        var m = elements;
        double t;
        t = m[1];
        m[1] = m[3];
        m[3] = t;
        t = m[2];
        m[2] = m[6];
        m[6] = t;
        t = m[5];
        m[5] = m[7];
        m[7] = t;
        return this;
    }
    public Matrix3 getNormalMatrix(Matrix4 m) => setFromMatrix4(m).invert().transpose();
    public Matrix3 transposeIntoArray(IList<double> r)
    {
        var m = elements;
        r[0] = m[0];
        r[1] = m[3];
        r[2] = m[6];
        r[3] = m[1];
        r[4] = m[4];
        r[5] = m[7];
        r[6] = m[2];
        r[7] = m[5];
        r[8] = m[8];
        return this;
    }
    public Matrix3 setUvTransform(double tx, double ty, double sx, double sy, double rotation, double cx, double cy)
    {
        double c = System.Math.Cos(rotation), s = System.Math.Sin(rotation);
        return set(sx * c, sx * s, -sx * (c * cx + s * cy) + cx + tx,
                   -sy * s, sy * c, -sy * (-s * cx + c * cy) + cy + ty,
                   0, 0, 1);
    }
    public Matrix3 scale(double sx, double sy)
    {
        premultiply(_m3.makeScale(sx, sy));
        return this;
    }
    public Matrix3 rotate(double theta)
    {
        premultiply(_m3.makeRotation(-theta));
        return this;
    }
    public Matrix3 translate(double tx, double ty)
    {
        premultiply(_m3.makeTranslation(tx, ty));
        return this;
    }
    public Matrix3 makeTranslation(Vector2 v) => set(1, 0, v.x, 0, 1, v.y, 0, 0, 1);
    public Matrix3 makeTranslation(double x, double y) => set(1, 0, x, 0, 1, y, 0, 0, 1);
    public Matrix3 makeRotation(double theta)
    {
        double c = System.Math.Cos(theta), s = System.Math.Sin(theta);
        return set(c, -s, 0, s, c, 0, 0, 0, 1);
    }
    public Matrix3 makeScale(double x, double y) => set(x, 0, 0, 0, y, 0, 0, 0, 1);
    public bool equals(Matrix3 m)
    {
        for (int i = 0; i < 9; i++)
        if (elements[i] != m.elements[i])
            return false;
        return true;
    }
    public Matrix3 fromArray(IList<double> a, int o = 0)
    {
        for (int i = 0; i < 9; i++)
            elements[i] = a[i + o];
        return this;
    }
    public Matrix3 fromArray(IList<float> a, int o = 0)
    {
        for (int i = 0; i < 9; i++)
            elements[i] = a[i + o];
        return this;
    }
    public double[] toArray() => (double[])elements.Clone();
    public IList<double> toArray(IList<double> a, int o = 0)
    {
        for (int i = 0; i < 9; i++)
            JsArr.Set(a, o + i, elements[i]);
        return a;
    }
    public virtual Matrix3 clone() => new Matrix3().fromArray(elements);
    public override string ToString() => "Matrix3(" + string.Join(", ", elements.Select(JsMath.NumberToString)) + ")";

    private static readonly Matrix3 _m3 = new();
}
