namespace BdvEngine.Three;

/// <summary>three.js <c>Matrix4</c>: column-major <see cref="elements"/>, column-vector maths
/// (<c>a.multiply(b)</c> = a·b, apply b first). <c>set(...)</c> takes row-major arguments, like three.</summary>
public class Matrix4
{
    public readonly double[] elements = { 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1 };
    public bool isMatrix4 => true;

    public Matrix4()
    {
    }
    public Matrix4(double n11, double n12, double n13, double n14, double n21, double n22, double n23, double n24,
                   double n31, double n32, double n33, double n34, double n41, double n42, double n43, double n44)
        => set(n11, n12, n13, n14, n21, n22, n23, n24, n31, n32, n33, n34, n41, n42, n43, n44);

    public Matrix4 set(double n11, double n12, double n13, double n14, double n21, double n22, double n23, double n24,
                       double n31, double n32, double n33, double n34, double n41, double n42, double n43, double n44)
    {
        var te = elements;
        te[0] = n11;
        te[4] = n12;
        te[8] = n13;
        te[12] = n14;
        te[1] = n21;
        te[5] = n22;
        te[9] = n23;
        te[13] = n24;
        te[2] = n31;
        te[6] = n32;
        te[10] = n33;
        te[14] = n34;
        te[3] = n41;
        te[7] = n42;
        te[11] = n43;
        te[15] = n44;
        return this;
    }
    public Matrix4 identity() => set(1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1);
    public virtual Matrix4 clone() => new Matrix4().fromArray(elements);
    public Matrix4 copy(Matrix4 m)
    {
        Array.Copy(m.elements, elements, 16);
        return this;
    }
    public Matrix4 copyPosition(Matrix4 m)
    {
        elements[12] = m.elements[12];
        elements[13] = m.elements[13];
        elements[14] = m.elements[14];
        return this;
    }
    public Matrix4 setFromMatrix3(Matrix3 m)
    {
        var me = m.elements;
        return set(me[0], me[3], me[6], 0, me[1], me[4], me[7], 0, me[2], me[5], me[8], 0, 0, 0, 0, 1);
    }
    public Matrix4 extractBasis(Vector3 xAxis, Vector3 yAxis, Vector3 zAxis)
    {
        if (determinantAffine() == 0)
        {
            xAxis.set(1, 0, 0);
            yAxis.set(0, 1, 0);
            zAxis.set(0, 0, 1);
            return this;
        }
        xAxis.setFromMatrixColumn(this, 0);
        yAxis.setFromMatrixColumn(this, 1);
        zAxis.setFromMatrixColumn(this, 2);
        return this;
    }
    public Matrix4 makeBasis(Vector3 xAxis, Vector3 yAxis, Vector3 zAxis)
        => set(xAxis.x, yAxis.x, zAxis.x, 0, xAxis.y, yAxis.y, zAxis.y, 0, xAxis.z, yAxis.z, zAxis.z, 0, 0, 0, 0, 1);
    public Matrix4 extractRotation(Matrix4 m)
    {
        if (m.determinantAffine() == 0)
            return identity();
        var te = elements;
        var me = m.elements;
        double sx = 1 / _v1.setFromMatrixColumn(m, 0).length(), sy = 1 / _v1.setFromMatrixColumn(m, 1).length(), sz = 1 / _v1.setFromMatrixColumn(m, 2).length();
        te[0] = me[0] * sx;
        te[1] = me[1] * sx;
        te[2] = me[2] * sx;
        te[3] = 0;
        te[4] = me[4] * sy;
        te[5] = me[5] * sy;
        te[6] = me[6] * sy;
        te[7] = 0;
        te[8] = me[8] * sz;
        te[9] = me[9] * sz;
        te[10] = me[10] * sz;
        te[11] = 0;
        te[12] = 0;
        te[13] = 0;
        te[14] = 0;
        te[15] = 1;
        return this;
    }
    public Matrix4 makeRotationFromEuler(Euler euler)
    {
        var te = elements;
        double x = euler.x, y = euler.y, z = euler.z;
        double a = System.Math.Cos(x), b = System.Math.Sin(x), c = System.Math.Cos(y), d = System.Math.Sin(y), e = System.Math.Cos(z), f = System.Math.Sin(z);
        switch (euler.order)
        {
            case "XYZ":
                {
                    double ae = a * e, af = a * f, be = b * e, bf = b * f;
                    te[0] = c * e;
                    te[4] = -c * f;
                    te[8] = d;
                    te[1] = af + be * d;
                    te[5] = ae - bf * d;
                    te[9] = -b * c;
                    te[2] = bf - ae * d;
                    te[6] = be + af * d;
                    te[10] = a * c;
                    break;
                }
            case "YXZ":
                {
                    double ce = c * e, cf = c * f, de = d * e, df = d * f;
                    te[0] = ce + df * b;
                    te[4] = de * b - cf;
                    te[8] = a * d;
                    te[1] = a * f;
                    te[5] = a * e;
                    te[9] = -b;
                    te[2] = cf * b - de;
                    te[6] = df + ce * b;
                    te[10] = a * c;
                    break;
                }
            case "ZXY":
                {
                    double ce = c * e, cf = c * f, de = d * e, df = d * f;
                    te[0] = ce - df * b;
                    te[4] = -a * f;
                    te[8] = de + cf * b;
                    te[1] = cf + de * b;
                    te[5] = a * e;
                    te[9] = df - ce * b;
                    te[2] = -a * d;
                    te[6] = b;
                    te[10] = a * c;
                    break;
                }
            case "ZYX":
                {
                    double ae = a * e, af = a * f, be = b * e, bf = b * f;
                    te[0] = c * e;
                    te[4] = be * d - af;
                    te[8] = ae * d + bf;
                    te[1] = c * f;
                    te[5] = bf * d + ae;
                    te[9] = af * d - be;
                    te[2] = -d;
                    te[6] = b * c;
                    te[10] = a * c;
                    break;
                }
            case "YZX":
                {
                    double ac = a * c, ad = a * d, bc = b * c, bd = b * d;
                    te[0] = c * e;
                    te[4] = bd - ac * f;
                    te[8] = bc * f + ad;
                    te[1] = f;
                    te[5] = a * e;
                    te[9] = -b * e;
                    te[2] = -d * e;
                    te[6] = ad * f + bc;
                    te[10] = ac - bd * f;
                    break;
                }
            case "XZY":
                {
                    double ac = a * c, ad = a * d, bc = b * c, bd = b * d;
                    te[0] = c * e;
                    te[4] = -f;
                    te[8] = d * e;
                    te[1] = ac * f + bd;
                    te[5] = a * e;
                    te[9] = ad * f - bc;
                    te[2] = bc * f - ad;
                    te[6] = b * e;
                    te[10] = bd * f + ac;
                    break;
                }
        }
        te[3] = 0;
        te[7] = 0;
        te[11] = 0;
        te[12] = 0;
        te[13] = 0;
        te[14] = 0;
        te[15] = 1;
        return this;
    }
    public Matrix4 makeRotationFromQuaternion(Quaternion q) => compose(_zero, q, _one);
    public Matrix4 lookAt(Vector3 eye, Vector3 target, Vector3 up)
    {
        var te = elements;
        _z.subVectors(eye, target);
        if (_z.lengthSq() == 0)
            _z.z = 1;
        _z.normalize();
        _x.crossVectors(up, _z);
        if (_x.lengthSq() == 0)
        {
            if (System.Math.Abs(up.z) == 1)
                _z.x += 0.0001;
            else
                _z.z += 0.0001;
            _z.normalize();
            _x.crossVectors(up, _z);
        }
        _x.normalize();
        _y.crossVectors(_z, _x);
        te[0] = _x.x;
        te[4] = _y.x;
        te[8] = _z.x;
        te[1] = _x.y;
        te[5] = _y.y;
        te[9] = _z.y;
        te[2] = _x.z;
        te[6] = _y.z;
        te[10] = _z.z;
        return this;
    }
    public Matrix4 multiply(Matrix4 m) => multiplyMatrices(this, m);
    public Matrix4 premultiply(Matrix4 m) => multiplyMatrices(m, this);
    public Matrix4 multiplyMatrices(Matrix4 a, Matrix4 b)
    {
        var ae = a.elements;
        var be = b.elements;
        var te = elements;
        double a11 = ae[0], a12 = ae[4], a13 = ae[8], a14 = ae[12], a21 = ae[1], a22 = ae[5], a23 = ae[9], a24 = ae[13];
        double a31 = ae[2], a32 = ae[6], a33 = ae[10], a34 = ae[14], a41 = ae[3], a42 = ae[7], a43 = ae[11], a44 = ae[15];
        double b11 = be[0], b12 = be[4], b13 = be[8], b14 = be[12], b21 = be[1], b22 = be[5], b23 = be[9], b24 = be[13];
        double b31 = be[2], b32 = be[6], b33 = be[10], b34 = be[14], b41 = be[3], b42 = be[7], b43 = be[11], b44 = be[15];
        te[0] = a11 * b11 + a12 * b21 + a13 * b31 + a14 * b41;
        te[4] = a11 * b12 + a12 * b22 + a13 * b32 + a14 * b42;
        te[8] = a11 * b13 + a12 * b23 + a13 * b33 + a14 * b43;
        te[12] = a11 * b14 + a12 * b24 + a13 * b34 + a14 * b44;
        te[1] = a21 * b11 + a22 * b21 + a23 * b31 + a24 * b41;
        te[5] = a21 * b12 + a22 * b22 + a23 * b32 + a24 * b42;
        te[9] = a21 * b13 + a22 * b23 + a23 * b33 + a24 * b43;
        te[13] = a21 * b14 + a22 * b24 + a23 * b34 + a24 * b44;
        te[2] = a31 * b11 + a32 * b21 + a33 * b31 + a34 * b41;
        te[6] = a31 * b12 + a32 * b22 + a33 * b32 + a34 * b42;
        te[10] = a31 * b13 + a32 * b23 + a33 * b33 + a34 * b43;
        te[14] = a31 * b14 + a32 * b24 + a33 * b34 + a34 * b44;
        te[3] = a41 * b11 + a42 * b21 + a43 * b31 + a44 * b41;
        te[7] = a41 * b12 + a42 * b22 + a43 * b32 + a44 * b42;
        te[11] = a41 * b13 + a42 * b23 + a43 * b33 + a44 * b43;
        te[15] = a41 * b14 + a42 * b24 + a43 * b34 + a44 * b44;
        return this;
    }
    public Matrix4 multiplyScalar(double s)
    {
        for (int i = 0; i < 16; i++)
            elements[i] *= s;
        return this;
    }
    public double determinant()
    {
        var te = elements;
        double n11 = te[0], n12 = te[4], n13 = te[8], n14 = te[12], n21 = te[1], n22 = te[5], n23 = te[9], n24 = te[13];
        double n31 = te[2], n32 = te[6], n33 = te[10], n34 = te[14], n41 = te[3], n42 = te[7], n43 = te[11], n44 = te[15];
        double t11 = n23 * n34 - n24 * n33, t12 = n22 * n34 - n24 * n32, t13 = n22 * n33 - n23 * n32;
        double t21 = n21 * n34 - n24 * n31, t22 = n21 * n33 - n23 * n31, t23 = n21 * n32 - n22 * n31;
        return n11 * (n42 * t11 - n43 * t12 + n44 * t13) - n12 * (n41 * t11 - n43 * t21 + n44 * t22)
             + n13 * (n41 * t12 - n42 * t21 + n44 * t23) - n14 * (n41 * t13 - n42 * t22 + n43 * t23);
    }
    public double determinantAffine()
    {
        var te = elements;
        double n11 = te[0], n12 = te[4], n13 = te[8], n21 = te[1], n22 = te[5], n23 = te[9], n31 = te[2], n32 = te[6], n33 = te[10];
        return n11 * (n22 * n33 - n23 * n32) - n12 * (n21 * n33 - n23 * n31) + n13 * (n21 * n32 - n22 * n31);
    }
    public Matrix4 transpose()
    {
        var te = elements;
        double t;
        t = te[1];
        te[1] = te[4];
        te[4] = t;
        t = te[2];
        te[2] = te[8];
        te[8] = t;
        t = te[6];
        te[6] = te[9];
        te[9] = t;
        t = te[3];
        te[3] = te[12];
        te[12] = t;
        t = te[7];
        te[7] = te[13];
        te[13] = t;
        t = te[11];
        te[11] = te[14];
        te[14] = t;
        return this;
    }
    public Matrix4 setPosition(Vector3 v)
    {
        elements[12] = v.x;
        elements[13] = v.y;
        elements[14] = v.z;
        return this;
    }
    public Matrix4 setPosition(double x, double y, double z)
    {
        elements[12] = x;
        elements[13] = y;
        elements[14] = z;
        return this;
    }
    public Matrix4 invert()
    {
        var te = elements;
        double n11 = te[0], n21 = te[1], n31 = te[2], n41 = te[3], n12 = te[4], n22 = te[5], n32 = te[6], n42 = te[7];
        double n13 = te[8], n23 = te[9], n33 = te[10], n43 = te[11], n14 = te[12], n24 = te[13], n34 = te[14], n44 = te[15];
        double t1 = n11 * n22 - n21 * n12, t2 = n11 * n32 - n31 * n12, t3 = n11 * n42 - n41 * n12, t4 = n21 * n32 - n31 * n22;
        double t5 = n21 * n42 - n41 * n22, t6 = n31 * n42 - n41 * n32, t7 = n13 * n24 - n23 * n14, t8 = n13 * n34 - n33 * n14;
        double t9 = n13 * n44 - n43 * n14, t10 = n23 * n34 - n33 * n24, t11 = n23 * n44 - n43 * n24, t12 = n33 * n44 - n43 * n34;
        double det = t1 * t12 - t2 * t11 + t3 * t10 + t4 * t9 - t5 * t8 + t6 * t7;
        if (det == 0)
            return set(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
        double di = 1 / det;
        te[0] = (n22 * t12 - n32 * t11 + n42 * t10) * di;
        te[1] = (n31 * t11 - n21 * t12 - n41 * t10) * di;
        te[2] = (n24 * t6 - n34 * t5 + n44 * t4) * di;
        te[3] = (n33 * t5 - n23 * t6 - n43 * t4) * di;
        te[4] = (n32 * t9 - n12 * t12 - n42 * t8) * di;
        te[5] = (n11 * t12 - n31 * t9 + n41 * t8) * di;
        te[6] = (n34 * t3 - n14 * t6 - n44 * t2) * di;
        te[7] = (n13 * t6 - n33 * t3 + n43 * t2) * di;
        te[8] = (n12 * t11 - n22 * t9 + n42 * t7) * di;
        te[9] = (n21 * t9 - n11 * t11 - n41 * t7) * di;
        te[10] = (n14 * t5 - n24 * t3 + n44 * t1) * di;
        te[11] = (n23 * t3 - n13 * t5 - n43 * t1) * di;
        te[12] = (n22 * t8 - n12 * t10 - n32 * t7) * di;
        te[13] = (n11 * t10 - n21 * t8 + n31 * t7) * di;
        te[14] = (n24 * t2 - n14 * t4 - n34 * t1) * di;
        te[15] = (n13 * t4 - n23 * t2 + n33 * t1) * di;
        return this;
    }
    public Matrix4 scale(Vector3 v)
    {
        var te = elements;
        double x = v.x, y = v.y, z = v.z;
        te[0] *= x;
        te[4] *= y;
        te[8] *= z;
        te[1] *= x;
        te[5] *= y;
        te[9] *= z;
        te[2] *= x;
        te[6] *= y;
        te[10] *= z;
        te[3] *= x;
        te[7] *= y;
        te[11] *= z;
        return this;
    }
    public double getMaxScaleOnAxis()
    {
        var te = elements;
        double sx = te[0] * te[0] + te[1] * te[1] + te[2] * te[2], sy = te[4] * te[4] + te[5] * te[5] + te[6] * te[6], sz = te[8] * te[8] + te[9] * te[9] + te[10] * te[10];
        return System.Math.Sqrt(System.Math.Max(sx, System.Math.Max(sy, sz)));
    }
    public Matrix4 makeTranslation(Vector3 v) => set(1, 0, 0, v.x, 0, 1, 0, v.y, 0, 0, 1, v.z, 0, 0, 0, 1);
    public Matrix4 makeTranslation(double x, double y, double z) => set(1, 0, 0, x, 0, 1, 0, y, 0, 0, 1, z, 0, 0, 0, 1);
    public Matrix4 makeRotationX(double t)
    {
        double c = System.Math.Cos(t), s = System.Math.Sin(t);
        return set(1, 0, 0, 0, 0, c, -s, 0, 0, s, c, 0, 0, 0, 0, 1);
    }
    public Matrix4 makeRotationY(double t)
    {
        double c = System.Math.Cos(t), s = System.Math.Sin(t);
        return set(c, 0, s, 0, 0, 1, 0, 0, -s, 0, c, 0, 0, 0, 0, 1);
    }
    public Matrix4 makeRotationZ(double t)
    {
        double c = System.Math.Cos(t), s = System.Math.Sin(t);
        return set(c, -s, 0, 0, s, c, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1);
    }
    public Matrix4 makeRotationAxis(Vector3 axis, double angle)
    {
        double c = System.Math.Cos(angle), s = System.Math.Sin(angle), t = 1 - c, x = axis.x, y = axis.y, z = axis.z, tx = t * x, ty = t * y;
        return set(tx * x + c, tx * y - s * z, tx * z + s * y, 0,
                   tx * y + s * z, ty * y + c, ty * z - s * x, 0,
                   tx * z - s * y, ty * z + s * x, t * z * z + c, 0,
                   0, 0, 0, 1);
    }
    public Matrix4 makeScale(double x, double y, double z) => set(x, 0, 0, 0, 0, y, 0, 0, 0, 0, z, 0, 0, 0, 0, 1);
    public Matrix4 makeShear(double xy, double xz, double yx, double yz, double zx, double zy) => set(1, yx, zx, 0, xy, 1, zy, 0, xz, yz, 1, 0, 0, 0, 0, 1);
    public Matrix4 compose(Vector3 position, Quaternion quaternion, Vector3 scale)
    {
        var te = elements;
        double x = quaternion._x, y = quaternion._y, z = quaternion._z, w = quaternion._w;
        double x2 = x + x, y2 = y + y, z2 = z + z;
        double xx = x * x2, xy = x * y2, xz = x * z2, yy = y * y2, yz = y * z2, zz = z * z2, wx = w * x2, wy = w * y2, wz = w * z2;
        double sx = scale.x, sy = scale.y, sz = scale.z;
        te[0] = (1 - (yy + zz)) * sx;
        te[1] = (xy + wz) * sx;
        te[2] = (xz - wy) * sx;
        te[3] = 0;
        te[4] = (xy - wz) * sy;
        te[5] = (1 - (xx + zz)) * sy;
        te[6] = (yz + wx) * sy;
        te[7] = 0;
        te[8] = (xz + wy) * sz;
        te[9] = (yz - wx) * sz;
        te[10] = (1 - (xx + yy)) * sz;
        te[11] = 0;
        te[12] = position.x;
        te[13] = position.y;
        te[14] = position.z;
        te[15] = 1;
        return this;
    }
    public Matrix4 decompose(Vector3 position, Quaternion quaternion, Vector3 scale)
    {
        var te = elements;
        position.x = te[12];
        position.y = te[13];
        position.z = te[14];
        double det = determinantAffine();
        if (det == 0)
        {
            scale.set(1, 1, 1);
            quaternion.identity();
            return this;
        }
        double sx = _v1.set(te[0], te[1], te[2]).length(), sy = _v1.set(te[4], te[5], te[6]).length(), sz = _v1.set(te[8], te[9], te[10]).length();
        if (det < 0)
            sx = -sx;
        _m1.copy(this);
        double ix = 1 / sx, iy = 1 / sy, iz = 1 / sz;
        var me = _m1.elements;
        me[0] *= ix;
        me[1] *= ix;
        me[2] *= ix;
        me[4] *= iy;
        me[5] *= iy;
        me[6] *= iy;
        me[8] *= iz;
        me[9] *= iz;
        me[10] *= iz;
        quaternion.setFromRotationMatrix(_m1);
        scale.x = sx;
        scale.y = sy;
        scale.z = sz;
        return this;
    }
    public Matrix4 makePerspective(double left, double right, double top, double bottom, double near, double far, int coordinateSystem = THREE.WebGLCoordinateSystem, bool reversedDepth = false)
    {
        var te = elements;
        double x = 2 * near / (right - left), y = 2 * near / (top - bottom), a = (right + left) / (right - left), b = (top + bottom) / (top - bottom), c, d;
        if (reversedDepth)
        {
            c = near / (far - near);
            d = far * near / (far - near);
        }
        else if (coordinateSystem == THREE.WebGLCoordinateSystem)
        {
            c = -(far + near) / (far - near);
            d = -2 * far * near / (far - near);
        }
        else
        {
            c = -far / (far - near);
            d = -far * near / (far - near);
        }
        te[0] = x;
        te[4] = 0;
        te[8] = a;
        te[12] = 0;
        te[1] = 0;
        te[5] = y;
        te[9] = b;
        te[13] = 0;
        te[2] = 0;
        te[6] = 0;
        te[10] = c;
        te[14] = d;
        te[3] = 0;
        te[7] = 0;
        te[11] = -1;
        te[15] = 0;
        return this;
    }
    public Matrix4 makeOrthographic(double left, double right, double top, double bottom, double near, double far, int coordinateSystem = THREE.WebGLCoordinateSystem, bool reversedDepth = false)
    {
        var te = elements;
        double x = 2 / (right - left), y = 2 / (top - bottom), a = -(right + left) / (right - left), b = -(top + bottom) / (top - bottom), c, d;
        if (reversedDepth)
        {
            c = 1 / (far - near);
            d = far / (far - near);
        }
        else if (coordinateSystem == THREE.WebGLCoordinateSystem)
        {
            c = -2 / (far - near);
            d = -(far + near) / (far - near);
        }
        else
        {
            c = -1 / (far - near);
            d = -near / (far - near);
        }
        te[0] = x;
        te[4] = 0;
        te[8] = 0;
        te[12] = a;
        te[1] = 0;
        te[5] = y;
        te[9] = 0;
        te[13] = b;
        te[2] = 0;
        te[6] = 0;
        te[10] = c;
        te[14] = d;
        te[3] = 0;
        te[7] = 0;
        te[11] = 0;
        te[15] = 1;
        return this;
    }
    public bool equals(Matrix4 m)
    {
        for (int i = 0; i < 16; i++)
        if (elements[i] != m.elements[i])
            return false;
        return true;
    }
    public Matrix4 fromArray(IList<double> a, int o = 0)
    {
        for (int i = 0; i < 16; i++)
            elements[i] = a[i + o];
        return this;
    }
    public Matrix4 fromArray(IList<float> a, int o = 0)
    {
        for (int i = 0; i < 16; i++)
            elements[i] = a[i + o];
        return this;
    }
    public Matrix4 fromArray(TypedArray a, int o = 0)
    {
        for (int i = 0; i < 16; i++)
            elements[i] = a[i + o];
        return this;
    }
    public double[] toArray() => (double[])elements.Clone();
    public IList<double> toArray(IList<double> a, int o = 0)
    {
        for (int i = 0; i < 16; i++)
            JsArr.Set(a, o + i, elements[i]);
        return a;
    }
    public IList<float> toArray(IList<float> a, int o = 0)
    {
        for (int i = 0; i < 16; i++)
            JsArr.Set(a, o + i, elements[i]);
        return a;
    }
    public TypedArray toArray(TypedArray a, int o = 0)
    {
        for (int i = 0; i < 16; i++)
            a[o + i] = elements[i];
        return a;
    }
    public override string ToString() => "Matrix4(" + string.Join(", ", elements.Select(JsMath.NumberToString)) + ")";

    /// <summary>Engine bridge: System.Numerics (row-vector) matrix with the same memory layout.</summary>
    public System.Numerics.Matrix4x4 ToNumerics()
    {
        var e = elements;
        return new((float)e[0], (float)e[1], (float)e[2], (float)e[3], (float)e[4], (float)e[5], (float)e[6], (float)e[7],
                   (float)e[8], (float)e[9], (float)e[10], (float)e[11], (float)e[12], (float)e[13], (float)e[14], (float)e[15]);
    }
    public Matrix4 FromNumerics(in System.Numerics.Matrix4x4 m)
    {
        var e = elements;
        e[0] = m.M11;
        e[1] = m.M12;
        e[2] = m.M13;
        e[3] = m.M14;
        e[4] = m.M21;
        e[5] = m.M22;
        e[6] = m.M23;
        e[7] = m.M24;
        e[8] = m.M31;
        e[9] = m.M32;
        e[10] = m.M33;
        e[11] = m.M34;
        e[12] = m.M41;
        e[13] = m.M42;
        e[14] = m.M43;
        e[15] = m.M44;
        return this;
    }

    private static readonly Vector3 _v1 = new(), _zero = new(0, 0, 0), _one = new(1, 1, 1), _x = new(), _y = new(), _z = new();
    private static readonly Matrix4 _m1 = new();
}
