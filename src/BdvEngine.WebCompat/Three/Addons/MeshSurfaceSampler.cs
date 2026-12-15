namespace BdvEngine.Three;

/// <summary>
/// three.js addon <c>MeshSurfaceSampler</c> (examples/jsm/math/MeshSurfaceSampler.js, r186 verbatim): random points on a
/// mesh's surface, faces weighted by area (× an optional weight attribute). <c>build()</c>, then <c>sample(position,
/// normal?, color?, uv?)</c>. Draws <c>Math.random</c> (captured at construction like three's <c>this.randomFunction =
/// Math.random</c>: the same calls in the same order as in a browser) unless <see cref="setRandomGenerator"/> replaces it;
/// the cumulative distribution is a Float32Array as in three, so the chosen faces match.
/// </summary>
public class MeshSurfaceSampler
{
    private static readonly Triangle _face = new();
    private static readonly Vector3 _color = new();
    private static readonly Vector2 _uva = new(), _uvb = new(), _uvc = new();

    public BufferGeometry geometry;
    public Func<double> randomFunction;
    public BufferAttribute? indexAttribute, positionAttribute, normalAttribute, colorAttribute, uvAttribute, weightAttribute;
    public Float32Array? distribution;

    public MeshSurfaceSampler(Mesh mesh)
    {
        geometry = mesh.geometry;
        randomFunction = JsMath.RandomFn;
        indexAttribute = geometry.index;
        positionAttribute = geometry.getAttribute("position");
        normalAttribute = geometry.getAttribute("normal");
        colorAttribute = geometry.getAttribute("color");
        uvAttribute = geometry.getAttribute("uv");
        weightAttribute = null;
        distribution = null;
    }

    public MeshSurfaceSampler setWeightAttribute(string? name)
    {
        weightAttribute = !string.IsNullOrEmpty(name) ? geometry.getAttribute(name) : null;
        return this;
    }

    public MeshSurfaceSampler build()
    {
        var indexAttribute = this.indexAttribute;
        var positionAttribute = this.positionAttribute!;
        var weightAttribute = this.weightAttribute;
        int totalFaces = indexAttribute != null ? indexAttribute.count / 3 : positionAttribute.count / 3;
        var faceWeights = new float[totalFaces];
        for (int i = 0; i < totalFaces; i++)
        {
            double faceWeight = 1;
            int i0 = 3 * i, i1 = 3 * i + 1, i2 = 3 * i + 2;
            if (indexAttribute != null)
            {
                i0 = (int)indexAttribute.getX(i0);
                i1 = (int)indexAttribute.getX(i1);
                i2 = (int)indexAttribute.getX(i2);
            }
            if (weightAttribute != null)
                faceWeight = weightAttribute.getX(i0) + weightAttribute.getX(i1) + weightAttribute.getX(i2);
            _face.a.fromBufferAttribute(positionAttribute, i0);
            _face.b.fromBufferAttribute(positionAttribute, i1);
            _face.c.fromBufferAttribute(positionAttribute, i2);
            faceWeight *= _face.getArea();
            faceWeights[i] = (float)faceWeight;
        }
        // (JS: a Float32Array, its sums rounded to float on store)
        var dist = new Float32Array(totalFaces);
        double cumulativeTotal = 0;
        for (int i = 0; i < totalFaces; i++)
        {
            cumulativeTotal += faceWeights[i];
            dist[i] = cumulativeTotal;
        }
        distribution = dist;
        return this;
    }

    public MeshSurfaceSampler setRandomGenerator(Func<double> randomFunction)
    {
        this.randomFunction = randomFunction;
        return this;
    }

    public MeshSurfaceSampler sample(Vector3 targetPosition, Vector3? targetNormal = null, Color? targetColor = null, Vector2? targetUV = null)
    {
        int faceIndex = _sampleFaceIndex();
        return _sampleFace(faceIndex, targetPosition, targetNormal, targetColor, targetUV);
    }

    public int _sampleFaceIndex()
    {
        var d = distribution!;
        double cumulativeTotal = d[d.length - 1];
        return _binarySearch(randomFunction() * cumulativeTotal);
    }

    public int _binarySearch(double x)
    {
        var dist = distribution!;
        int start = 0, end = dist.length - 1, index = -1;
        while (start <= end)
        {
            int mid = (int)Math.Ceiling((start + end) / 2.0);
            if (mid == 0 || dist[mid - 1] <= x && dist[mid] > x)
            {
                index = mid;
                break;
            }
            else if (x < dist[mid])
                end = mid - 1;
            else
                start = mid + 1;
        }
        return index;
    }

    public MeshSurfaceSampler _sampleFace(int faceIndex, Vector3 targetPosition, Vector3? targetNormal = null, Color? targetColor = null, Vector2? targetUV = null)
    {
        double u = randomFunction();
        double v = randomFunction();
        if (u + v > 1)
        {
            u = 1 - u;
            v = 1 - v;
        }
        int i0 = faceIndex * 3, i1 = faceIndex * 3 + 1, i2 = faceIndex * 3 + 2;
        if (indexAttribute != null)
        {
            i0 = (int)indexAttribute.getX(i0);
            i1 = (int)indexAttribute.getX(i1);
            i2 = (int)indexAttribute.getX(i2);
        }
        _face.a.fromBufferAttribute(positionAttribute!, i0);
        _face.b.fromBufferAttribute(positionAttribute!, i1);
        _face.c.fromBufferAttribute(positionAttribute!, i2);
        targetPosition.set(0, 0, 0).addScaledVector(_face.a, u).addScaledVector(_face.b, v).addScaledVector(_face.c, 1 - (u + v));
        if (targetNormal != null)
        {
            if (normalAttribute != null)
            {
                _face.a.fromBufferAttribute(normalAttribute, i0);
                _face.b.fromBufferAttribute(normalAttribute, i1);
                _face.c.fromBufferAttribute(normalAttribute, i2);
                targetNormal.set(0, 0, 0).addScaledVector(_face.a, u).addScaledVector(_face.b, v).addScaledVector(_face.c, 1 - (u + v)).normalize();
            }
            else
                _face.getNormal(targetNormal);
        }
        if (targetColor != null && colorAttribute != null)
        {
            _face.a.fromBufferAttribute(colorAttribute, i0);
            _face.b.fromBufferAttribute(colorAttribute, i1);
            _face.c.fromBufferAttribute(colorAttribute, i2);
            _color.set(0, 0, 0).addScaledVector(_face.a, u).addScaledVector(_face.b, v).addScaledVector(_face.c, 1 - (u + v));
            targetColor.r = _color.x;
            targetColor.g = _color.y;
            targetColor.b = _color.z;
        }
        if (targetUV != null && uvAttribute != null)
        {
            _uva.fromBufferAttribute(uvAttribute, i0);
            _uvb.fromBufferAttribute(uvAttribute, i1);
            _uvc.fromBufferAttribute(uvAttribute, i2);
            targetUV.set(0, 0).addScaledVector(_uva, u).addScaledVector(_uvb, v).addScaledVector(_uvc, 1 - (u + v));
        }
        return this;
    }
}
