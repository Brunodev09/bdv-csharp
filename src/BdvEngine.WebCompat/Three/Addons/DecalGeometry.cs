namespace BdvEngine.Three;

/// <summary>
/// three.js addon <c>DecalGeometry(mesh, position, orientation, size)</c> (examples/jsm/geometries/DecalGeometry.js, r186
/// verbatim): the part of <paramref name="mesh"/>'s triangles inside a box projector (at <c>position</c>, rotated by
/// <c>orientation</c>, <c>size</c> wide / high / deep), clipped against its 6 planes, in world space, with uvs across the box
/// and the mesh's normals.
/// </summary>
public class DecalGeometry : BufferGeometry
{
    public DecalGeometry(Mesh? mesh = null, Vector3? position = null, Euler? orientation = null, Vector3? size = null)
    {
        mesh ??= new Mesh(null);
        position ??= new Vector3();
        orientation ??= new Euler();
        size ??= new Vector3(1, 1, 1);
        type = "DecalGeometry";
        var vertices = new List<double>();
        var normals = new List<double>();
        var uvs = new List<double>();
        var plane = new Vector3();
        var normalMatrix = new Matrix3().getNormalMatrix(mesh.matrixWorld);
        var projectorMatrix = new Matrix4();
        projectorMatrix.makeRotationFromEuler(orientation);
        projectorMatrix.setPosition(position);
        var projectorMatrixInverse = new Matrix4();
        projectorMatrixInverse.copy(projectorMatrix).invert();
        var sz = size;

        Generate();
        setAttribute("position", new Float32BufferAttribute(vertices, 3));
        setAttribute("uv", new Float32BufferAttribute(uvs, 2));
        if (normals.Count > 0)
            setAttribute("normal", new Float32BufferAttribute(normals, 3));

        void Generate()
        {
            var decalVertices = new List<DecalVertex>();
            var vertex = new Vector3();
            var normal = new Vector3();
            var geometry = mesh.geometry;
            var positionAttribute = geometry.getAttribute("position");
            var normalAttribute = geometry.getAttribute("normal");
            if (geometry.index != null)
            {
                var index = geometry.index;
                for (int i = 0; i < index.count; i++)
                {
                    vertex.fromBufferAttribute(positionAttribute!, (int)index.getX(i));
                    if (normalAttribute != null)
                    {
                        normal.fromBufferAttribute(normalAttribute, (int)index.getX(i));
                        PushDecalVertex(decalVertices, vertex, normal);
                    }
                    else
                        PushDecalVertex(decalVertices, vertex);
                }
            }
            else
            {
                if (positionAttribute == null)
                    return;   // empty geometry
                for (int i = 0; i < positionAttribute.count; i++)
                {
                    vertex.fromBufferAttribute(positionAttribute, i);
                    if (normalAttribute != null)
                    {
                        normal.fromBufferAttribute(normalAttribute, i);
                        PushDecalVertex(decalVertices, vertex, normal);
                    }
                    else
                        PushDecalVertex(decalVertices, vertex);
                }
            }
            decalVertices = ClipGeometry(decalVertices, plane.set(1, 0, 0));
            decalVertices = ClipGeometry(decalVertices, plane.set(-1, 0, 0));
            decalVertices = ClipGeometry(decalVertices, plane.set(0, 1, 0));
            decalVertices = ClipGeometry(decalVertices, plane.set(0, -1, 0));
            decalVertices = ClipGeometry(decalVertices, plane.set(0, 0, 1));
            decalVertices = ClipGeometry(decalVertices, plane.set(0, 0, -1));
            foreach (var decalVertex in decalVertices)
            {
                uvs.Add(0.5 + decalVertex.position.x / sz.x);
                uvs.Add(0.5 + decalVertex.position.y / sz.y);
                decalVertex.position.applyMatrix4(projectorMatrix);
                vertices.Add(decalVertex.position.x);
                vertices.Add(decalVertex.position.y);
                vertices.Add(decalVertex.position.z);
                if (decalVertex.normal != null)
                {
                    normals.Add(decalVertex.normal.x);
                    normals.Add(decalVertex.normal.y);
                    normals.Add(decalVertex.normal.z);
                }
            }
        }

        void PushDecalVertex(List<DecalVertex> decalVertices, Vector3 vertex, Vector3? normal = null)
        {
            vertex.applyMatrix4(mesh.matrixWorld);
            vertex.applyMatrix4(projectorMatrixInverse);
            if (normal != null)
            {
                normal.applyNormalMatrix(normalMatrix);
                decalVertices.Add(new DecalVertex(vertex.clone(), normal.clone()));
            }
            else
                decalVertices.Add(new DecalVertex(vertex.clone()));
        }

        List<DecalVertex> ClipGeometry(List<DecalVertex> inVertices, Vector3 p)
        {
            var outVertices = new List<DecalVertex>();
            double s = 0.5 * Math.Abs(sz.dot(p));
            for (int i = 0; i + 2 < inVertices.Count; i += 3)
            {
                DecalVertex? nV1 = null, nV2 = null, nV3 = null, nV4 = null;
                double d1 = inVertices[i + 0].position.dot(p) - s;
                double d2 = inVertices[i + 1].position.dot(p) - s;
                double d3 = inVertices[i + 2].position.dot(p) - s;
                bool v1Out = d1 > 0, v2Out = d2 > 0, v3Out = d3 > 0;
                int total = (v1Out ? 1 : 0) + (v2Out ? 1 : 0) + (v3Out ? 1 : 0);
                switch (total)
                {
                    case 0:
                        outVertices.Add(inVertices[i]);
                        outVertices.Add(inVertices[i + 1]);
                        outVertices.Add(inVertices[i + 2]);
                        break;
                    case 1:
                        {
                            if (v1Out)
                            {
                                nV1 = inVertices[i + 1];
                                nV2 = inVertices[i + 2];
                                nV3 = Clip(inVertices[i], nV1, p, s);
                                nV4 = Clip(inVertices[i], nV2, p, s);
                            }
                            if (v2Out)
                            {
                                nV1 = inVertices[i];
                                nV2 = inVertices[i + 2];
                                nV3 = Clip(inVertices[i + 1], nV1, p, s);
                                nV4 = Clip(inVertices[i + 1], nV2, p, s);
                                outVertices.Add(nV3);
                                outVertices.Add(nV2.clone());
                                outVertices.Add(nV1.clone());
                                outVertices.Add(nV2.clone());
                                outVertices.Add(nV3.clone());
                                outVertices.Add(nV4);
                                break;
                            }
                            if (v3Out)
                            {
                                nV1 = inVertices[i];
                                nV2 = inVertices[i + 1];
                                nV3 = Clip(inVertices[i + 2], nV1, p, s);
                                nV4 = Clip(inVertices[i + 2], nV2, p, s);
                            }
                            outVertices.Add(nV1!.clone());
                            outVertices.Add(nV2!.clone());
                            outVertices.Add(nV3!);
                            outVertices.Add(nV4!);
                            outVertices.Add(nV3!.clone());
                            outVertices.Add(nV2!.clone());
                            break;
                        }
                    case 2:
                        if (!v1Out)
                        {
                            nV1 = inVertices[i].clone();
                            nV2 = Clip(nV1, inVertices[i + 1], p, s);
                            nV3 = Clip(nV1, inVertices[i + 2], p, s);
                            outVertices.Add(nV1);
                            outVertices.Add(nV2);
                            outVertices.Add(nV3);
                        }
                        if (!v2Out)
                        {
                            nV1 = inVertices[i + 1].clone();
                            nV2 = Clip(nV1, inVertices[i + 2], p, s);
                            nV3 = Clip(nV1, inVertices[i], p, s);
                            outVertices.Add(nV1);
                            outVertices.Add(nV2);
                            outVertices.Add(nV3);
                        }
                        if (!v3Out)
                        {
                            nV1 = inVertices[i + 2].clone();
                            nV2 = Clip(nV1, inVertices[i], p, s);
                            nV3 = Clip(nV1, inVertices[i + 1], p, s);
                            outVertices.Add(nV1);
                            outVertices.Add(nV2);
                            outVertices.Add(nV3);
                        }
                        break;
                    case 3:
                        break;
                }
            }
            return outVertices;
        }

        static DecalVertex Clip(DecalVertex v0, DecalVertex v1, Vector3 p, double s)
        {
            double d0 = v0.position.dot(p) - s;
            double d1 = v1.position.dot(p) - s;
            double s0 = d0 / (d0 - d1);
            var pos = new Vector3(
                v0.position.x + s0 * (v1.position.x - v0.position.x),
                v0.position.y + s0 * (v1.position.y - v0.position.y),
                v0.position.z + s0 * (v1.position.z - v0.position.z));
            Vector3? n = null;
            if (v0.normal != null && v1.normal != null)
                n = new Vector3(
                    v0.normal.x + s0 * (v1.normal.x - v0.normal.x),
                    v0.normal.y + s0 * (v1.normal.y - v0.normal.y),
                    v0.normal.z + s0 * (v1.normal.z - v0.normal.z));
            return new DecalVertex(pos, n);
        }
    }
}

/// <summary>three.js addon <c>DecalVertex</c> (a decal's vertex while clipping: position + optional normal).</summary>
public class DecalVertex
{
    public Vector3 position;
    public Vector3? normal;
    public DecalVertex(Vector3 position, Vector3? normal = null)
    {
        this.position = position;
        this.normal = normal;
    }
    public DecalVertex clone() => new(position.clone(), normal?.clone());
}
