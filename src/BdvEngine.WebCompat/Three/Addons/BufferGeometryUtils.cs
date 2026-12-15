namespace BdvEngine.Three;

/// <summary>three.js addon <c>examples/jsm/utils/BufferGeometryUtils.js</c> (merge / weld / draw-mode / crease helpers).
/// Interleaved-attribute and morph-computation helpers are not ported.</summary>
public static class BufferGeometryUtils
{
    /// <summary>Merges geometries with compatible attributes into one (optionally one group per input). Returns null on
    /// incompatible inputs (and logs why), like three.</summary>
    public static BufferGeometry? mergeGeometries(IList<BufferGeometry> geometries, bool useGroups = false)
    {
        bool isIndexed = geometries[0].index != null;
        var attributesUsed = new HashSet<string>(geometries[0].attributes.Keys);
        var morphAttributesUsed = new HashSet<string>(geometries[0].morphAttributes.Keys);
        var attributes = new Dictionary<string, List<BufferAttribute>>();
        var attributeOrder = new List<string>();
        var morphAttributes = new Dictionary<string, List<List<BufferAttribute>>>();
        var morphOrder = new List<string>();
        bool morphTargetsRelative = geometries[0].morphTargetsRelative;
        var mergedGeometry = new BufferGeometry();
        int offset = 0;
        for (int i = 0; i < geometries.Count; ++i)
        {
            var geometry = geometries[i];
            int attributesCount = 0;
            if (isIndexed != (geometry.index != null))
            {
                Console.Error.WriteLine("THREE.BufferGeometryUtils: .mergeGeometries() failed with geometry at index " + i + ". All geometries must have compatible attributes; make sure index attribute exists among all geometries, or in none of them.");
                return null;
            }
            foreach (var (name, attr) in geometry.attributes)
            {
                if (!attributesUsed.Contains(name))
                {
                    Console.Error.WriteLine("THREE.BufferGeometryUtils: .mergeGeometries() failed with geometry at index " + i + ". All geometries must have compatible attributes; make sure \"" + name + "\" attribute exists among all geometries, or in none of them.");
                    return null;
                }
                if (!attributes.TryGetValue(name, out var list))
                {
                    attributes[name] = list = new List<BufferAttribute>();
                    attributeOrder.Add(name);
                }
                list.Add(attr);
                attributesCount++;
            }
            if (attributesCount != attributesUsed.Count)
            {
                Console.Error.WriteLine("THREE.BufferGeometryUtils: .mergeGeometries() failed with geometry at index " + i + ". Make sure all geometries have the same number of attributes.");
                return null;
            }
            if (morphTargetsRelative != geometry.morphTargetsRelative)
            {
                Console.Error.WriteLine("THREE.BufferGeometryUtils: .mergeGeometries() failed with geometry at index " + i + ". .morphTargetsRelative must be consistent throughout all geometries.");
                return null;
            }
            foreach (var (name, mlist) in geometry.morphAttributes)
            {
                if (!morphAttributesUsed.Contains(name))
                {
                    Console.Error.WriteLine("THREE.BufferGeometryUtils: .mergeGeometries() failed with geometry at index " + i + ".  .morphAttributes must be consistent throughout all geometries.");
                    return null;
                }
                if (!morphAttributes.TryGetValue(name, out var ml))
                {
                    morphAttributes[name] = ml = new List<List<BufferAttribute>>();
                    morphOrder.Add(name);
                }
                ml.Add(mlist);
            }
            if (useGroups)
            {
                int count;
                if (isIndexed)
                    count = geometry.index!.count;
                else if (geometry.getAttribute("position") is BufferAttribute pos)
                    count = pos.count;
                else
                {
                    Console.Error.WriteLine("THREE.BufferGeometryUtils: .mergeGeometries() failed with geometry at index " + i + ". The geometry must have either an index or a position attribute");
                    return null;
                }
                mergedGeometry.addGroup(offset, count, i);
                offset += count;
            }
        }
        if (isIndexed)
        {
            int indexOffset = 0;
            var mergedIndex = new List<double>();
            for (int i = 0; i < geometries.Count; ++i)
            {
                var index = geometries[i].index!;
                for (int j = 0; j < index.count; ++j)
                    mergedIndex.Add(index.getX(j) + indexOffset);
                indexOffset += geometries[i].attributes.position.count;
            }
            mergedGeometry.setIndex(mergedIndex);
        }
        foreach (var name in attributeOrder)
        {
            var mergedAttribute = mergeAttributes(attributes[name]);
            if (mergedAttribute == null)
            {
                Console.Error.WriteLine("THREE.BufferGeometryUtils: .mergeGeometries() failed while trying to merge the " + name + " attribute.");
                return null;
            }
            mergedGeometry.setAttribute(name, mergedAttribute);
        }
        foreach (var name in morphOrder)
        {
            int numMorphTargets = morphAttributes[name][0].Count;
            if (numMorphTargets == 0)
                continue;
            mergedGeometry.morphAttributes[name] = new List<BufferAttribute>();
            for (int i = 0; i < numMorphTargets; ++i)
            {
                var toMerge = new List<BufferAttribute>();
                for (int j = 0; j < morphAttributes[name].Count; ++j)
                    toMerge.Add(morphAttributes[name][j][i]);
                var mergedMorphAttribute = mergeAttributes(toMerge);
                if (mergedMorphAttribute == null)
                {
                    Console.Error.WriteLine("THREE.BufferGeometryUtils: .mergeGeometries() failed while trying to merge the " + name + " morphAttribute.");
                    return null;
                }
                mergedGeometry.morphAttributes[name].Add(mergedMorphAttribute);
            }
        }
        return mergedGeometry;
    }

    /// <summary>Concatenates attributes of the same array type / itemSize / normalized / gpuType. Null on mismatch.</summary>
    public static BufferAttribute? mergeAttributes(IList<BufferAttribute> attributes)
    {
        Type? arrayType = null;
        int itemSize = -1;
        bool? normalized = null;
        int gpuType = -1;
        int arrayLength = 0;
        for (int i = 0; i < attributes.Count; ++i)
        {
            var attribute = attributes[i];
            arrayType ??= attribute.array.GetType();
            if (arrayType != attribute.array.GetType())
            {
                Console.Error.WriteLine("THREE.BufferGeometryUtils: .mergeAttributes() failed. BufferAttribute.array must be of consistent array types across matching attributes.");
                return null;
            }
            if (itemSize == -1)
                itemSize = attribute.itemSize;
            if (itemSize != attribute.itemSize)
            {
                Console.Error.WriteLine("THREE.BufferGeometryUtils: .mergeAttributes() failed. BufferAttribute.itemSize must be consistent across matching attributes.");
                return null;
            }
            normalized ??= attribute.normalized;
            if (normalized != attribute.normalized)
            {
                Console.Error.WriteLine("THREE.BufferGeometryUtils: .mergeAttributes() failed. BufferAttribute.normalized must be consistent across matching attributes.");
                return null;
            }
            if (gpuType == -1)
                gpuType = attribute.gpuType;
            if (gpuType != attribute.gpuType)
            {
                Console.Error.WriteLine("THREE.BufferGeometryUtils: .mergeAttributes() failed. BufferAttribute.gpuType must be consistent across matching attributes.");
                return null;
            }
            arrayLength += attribute.count * itemSize;
        }
        var array = attributes[0].array.CloneEmpty(arrayLength);
        var result = new BufferAttribute(array, itemSize, normalized ?? false);
        int offset = 0;
        for (int i = 0; i < attributes.Count; ++i)
        {
            var attribute = attributes[i];
            array.set(attribute.array, offset);
            offset += attribute.count * itemSize;
        }
        result.gpuType = gpuType;
        return result;
    }

    /// <summary>Deep copy of an attribute (array cloned).</summary>
    public static BufferAttribute deepCloneAttribute(BufferAttribute attribute) => attribute.clone();

    /// <summary>Total byte size of the geometry's attributes and index.</summary>
    public static int estimateBytesUsed(BufferGeometry geometry)
    {
        int mem = 0;
        foreach (var attr in geometry.attributes.Values)
            mem += attr.count * attr.itemSize * attr.array.BYTES_PER_ELEMENT;
        var indices = geometry.getIndex();
        if (indices != null)
            mem += indices.count * indices.itemSize * indices.array.BYTES_PER_ELEMENT;
        return mem;
    }

    /// <summary>Welds vertices whose every attribute matches within <paramref name="tolerance"/> (quantized hash), returning a
    /// new indexed geometry (three's vertex order: first occurrence wins).</summary>
    public static BufferGeometry mergeVertices(BufferGeometry geometry, double tolerance = 1e-4)
    {
        tolerance = Math.Max(tolerance, 2.220446049250313e-16);
        var hashToIndex = new Dictionary<string, int>();
        var indices = geometry.getIndex();
        var positions = geometry.getAttribute("position")!;
        int vertexCount = indices != null ? indices.count : positions.count;
        int nextIndex = 0;
        var attributeNames = geometry.attributes.Keys.ToList();
        var tmpAttributes = new Dictionary<string, BufferAttribute>();
        var tmpMorphAttributes = new Dictionary<string, List<BufferAttribute>>();
        var newIndices = new List<double>();
        foreach (var name in attributeNames)
        {
            var attr = geometry.attributes[name];
            tmpAttributes[name] = new BufferAttribute(attr.array.CloneEmpty(attr.count * attr.itemSize), attr.itemSize, attr.normalized);
            if (geometry.morphAttributes.TryGetValue(name, out var morphAttrs))
            {
                if (!tmpMorphAttributes.TryGetValue(name, out var tl))
                    tmpMorphAttributes[name] = tl = new List<BufferAttribute>();
                for (int m = 0; m < morphAttrs.Count; m++)
                {
                    var morphAttr = morphAttrs[m];
                    var na = new BufferAttribute(morphAttr.array.CloneEmpty(morphAttr.count * morphAttr.itemSize), morphAttr.itemSize, morphAttr.normalized);
                    if (m < tl.Count)
                        tl[m] = na;
                    else
                        tl.Add(na);
                }
            }
        }
        double halfTolerance = tolerance * 0.5;
        double exponent = Math.Log10(1 / tolerance);
        double hashMultiplier = Math.Pow(10, exponent);
        double hashAdditive = halfTolerance * hashMultiplier;
        var sb = new System.Text.StringBuilder();
        for (int i = 0; i < vertexCount; i++)
        {
            int index = indices != null ? (int)indices.getX(i) : i;
            sb.Clear();
            for (int j = 0, l = attributeNames.Count; j < l; j++)
            {
                var attribute = geometry.getAttribute(attributeNames[j])!;
                int itemSize = attribute.itemSize;
                for (int k = 0; k < itemSize; k++)
                {
                    sb.Append(EdgesGeometry.Int(Math.Truncate(Get(attribute, k, index) * hashMultiplier + hashAdditive)));
                    sb.Append(',');
                }
            }
            string hash = sb.ToString();
            if (hashToIndex.TryGetValue(hash, out int existing))
                newIndices.Add(existing);
            else
            {
                for (int j = 0, l = attributeNames.Count; j < l; j++)
                {
                    string name = attributeNames[j];
                    var attribute = geometry.getAttribute(name)!;
                    geometry.morphAttributes.TryGetValue(name, out var morphAttrs);
                    int itemSize = attribute.itemSize;
                    var newArray = tmpAttributes[name];
                    tmpMorphAttributes.TryGetValue(name, out var newMorphArrays);
                    for (int k = 0; k < itemSize; k++)
                    {
                        Set(newArray, k, nextIndex, Get(attribute, k, index));
                        if (morphAttrs != null)
                            for (int m = 0, ml = morphAttrs.Count; m < ml; m++)
                                Set(newMorphArrays![m], k, nextIndex, Get(morphAttrs[m], k, index));
                    }
                }
                hashToIndex[hash] = nextIndex;
                newIndices.Add(nextIndex);
                nextIndex++;
            }
        }
        var result = geometry.clone();
        foreach (var name in attributeNames)
        {
            var tmpAttribute = tmpAttributes[name];
            result.setAttribute(name, new BufferAttribute(Slice(tmpAttribute.array, nextIndex * tmpAttribute.itemSize), tmpAttribute.itemSize, tmpAttribute.normalized));
            if (!tmpMorphAttributes.TryGetValue(name, out var tml))
                continue;
            for (int j = 0; j < tml.Count; j++)
            {
                var tm = tml[j];
                result.morphAttributes[name][j] = new BufferAttribute(Slice(tm.array, nextIndex * tm.itemSize), tm.itemSize, tm.normalized);
            }
        }
        result.setIndex(newIndices);
        return result;

        static double Get(BufferAttribute a, int k, int i) => k switch
        {
            0 => a.getX(i),
            1 => a.getY(i),
            2 => a.getZ(i),
            _ => a.getW(i)
        };
        static void Set(BufferAttribute a, int k, int i, double v)
        {
            switch (k)
            {
                case 0:
                    a.setX(i, v);
                    break;
                case 1:
                    a.setY(i, v);
                    break;
                case 2:
                    a.setZ(i, v);
                    break;
                default:
                    a.setW(i, v);
                    break;
            }
        }
        static TypedArray Slice(TypedArray src, int length)
        {
            var dst = src.CloneEmpty(length);
            for (int i = 0; i < length; i++)
                dst[i] = src[i];
            return dst;
        }
    }

    /// <summary>Rewrites a triangle-strip or triangle-fan index (generated if absent) as a plain triangle list (in place).</summary>
    public static BufferGeometry toTrianglesDrawMode(BufferGeometry geometry, int drawMode)
    {
        if (drawMode == THREE.TrianglesDrawMode)
        {
            Console.WriteLine("THREE.BufferGeometryUtils.toTrianglesDrawMode(): Geometry already defined as triangles.");
            return geometry;
        }
        if (drawMode == THREE.TriangleFanDrawMode || drawMode == THREE.TriangleStripDrawMode)
        {
            var index = geometry.getIndex();
            if (index == null)
            {
                var indices = new List<int>();
                var position = geometry.getAttribute("position");
                if (position != null)
                {
                    for (int i = 0; i < position.count; i++)
                        indices.Add(i);
                    geometry.setIndex(indices);
                    index = geometry.getIndex()!;
                }
                else
                {
                    Console.Error.WriteLine("THREE.BufferGeometryUtils.toTrianglesDrawMode(): Undefined position attribute. Processing not possible.");
                    return geometry;
                }
            }
            int numberOfTriangles = index.count - 2;
            var newIndices = new List<double>();
            if (drawMode == THREE.TriangleFanDrawMode)
            {
                for (int i = 1; i <= numberOfTriangles; i++)
                {
                    newIndices.Add(index.getX(0));
                    newIndices.Add(index.getX(i));
                    newIndices.Add(index.getX(i + 1));
                }
            }
            else
            {
                for (int i = 0; i < numberOfTriangles; i++)
                {
                    if (i % 2 == 0)
                    {
                        newIndices.Add(index.getX(i));
                        newIndices.Add(index.getX(i + 1));
                        newIndices.Add(index.getX(i + 2));
                    }
                    else
                    {
                        newIndices.Add(index.getX(i + 2));
                        newIndices.Add(index.getX(i + 1));
                        newIndices.Add(index.getX(i));
                    }
                }
            }
            if (newIndices.Count / 3 != numberOfTriangles)
                Console.Error.WriteLine("THREE.BufferGeometryUtils.toTrianglesDrawMode(): Unable to generate correct amount of triangles.");
            geometry.setIndex(newIndices);
            geometry.clearGroups();
            return geometry;
        }
        Console.Error.WriteLine("THREE.BufferGeometryUtils.toTrianglesDrawMode(): Unknown draw mode: " + drawMode);
        return geometry;
    }

    /// <summary>Reorders the index so groups with the same material index are contiguous, then merges them (in place).</summary>
    public static BufferGeometry mergeGroups(BufferGeometry geometry)
    {
        if (geometry.groups.Count == 0)
        {
            Console.WriteLine("THREE.BufferGeometryUtils.mergeGroups(): No groups are defined. Nothing to merge.");
            return geometry;
        }
        var groups = geometry.groups
            .OrderBy(g => g.materialIndex).ThenBy(g => g.start).ToList();   // stable, same keys as three's comparator
        if (geometry.getIndex() == null)
        {
            var positionAttribute = geometry.getAttribute("position")!;
            var indices = new List<int>();
            for (int i = 0; i < positionAttribute.count; i += 3)
            {
                indices.Add(i);
                indices.Add(i + 1);
                indices.Add(i + 2);
            }
            geometry.setIndex(indices);
        }
        var index = geometry.getIndex()!;
        var newIndices = new List<double>();
        for (int i = 0; i < groups.Count; i++)
        {
            var group = groups[i];
            int groupStart = group.start;
            double groupLength = groupStart + group.count;
            for (int j = groupStart; j < groupLength; j++)
                newIndices.Add(index.getX(j));
        }
        geometry.dispose();
        geometry.setIndex(newIndices);
        int start = 0;
        for (int i = 0; i < groups.Count; i++)
        {
            var group = groups[i];
            group.start = start;
            start += (int)group.count;
        }
        var currentGroup = groups[0];
        geometry.groups = new List<GeometryGroup> { currentGroup };
        for (int i = 1; i < groups.Count; i++)
        {
            var group = groups[i];
            if (currentGroup.materialIndex == group.materialIndex)
                currentGroup.count += group.count;
            else
            {
                currentGroup = group;
                geometry.groups.Add(currentGroup);
            }
        }
        return geometry;
    }

    /// <summary>Non-indexed copy (or the geometry itself if already non-indexed) with smooth normals except across edges
    /// sharper than <paramref name="creaseAngle"/> (radians).</summary>
    public static BufferGeometry toCreasedNormals(BufferGeometry geometry, double creaseAngle = Math.PI / 3)
    {
        var resultGeometry = geometry.index != null ? geometry.toNonIndexed() : geometry;
        var posAttr = resultGeometry.attributes.position;
        int vertexCount = posAttr.count;
        TypedArray positions;
        if (posAttr.isBufferAttribute && posAttr.itemSize == 3 && !posAttr.normalized)
            positions = posAttr.array;
        else
        {
            positions = new Float64Array(vertexCount * 3);
            for (int i = 0; i < vertexCount; i++)
            {
                positions[3 * i + 0] = posAttr.getX(i);
                positions[3 * i + 1] = posAttr.getY(i);
                positions[3 * i + 2] = posAttr.getZ(i);
            }
        }
        double creaseDot = Math.Cos(creaseAngle);
        double hashMultiplier = (1 + 1e-10) * 1e2;
        int faceCount = vertexCount / 3;
        var faceNormals = new double[faceCount * 3];
        for (int f = 0; f < faceCount; f++)
        {
            int f9 = 9 * f;
            double ax = positions[f9 + 0], ay = positions[f9 + 1], az = positions[f9 + 2];
            double bx = positions[f9 + 3], by = positions[f9 + 4], bz = positions[f9 + 5];
            double cx = positions[f9 + 6], cy = positions[f9 + 7], cz = positions[f9 + 8];
            double v1x = cx - bx, v1y = cy - by, v1z = cz - bz;
            double v2x = ax - bx, v2y = ay - by, v2z = az - bz;
            double nx = v1y * v2z - v1z * v2y;
            double ny = v1z * v2x - v1x * v2z;
            double nz = v1x * v2y - v1y * v2x;
            double len = Math.Sqrt(nx * nx + ny * ny + nz * nz);
            double invLength = 1 / (len != 0 && !double.IsNaN(len) ? len : 1);
            faceNormals[3 * f + 0] = nx * invLength;
            faceNormals[3 * f + 1] = ny * invLength;
            faceNormals[3 * f + 2] = nz * invLength;
        }
        var vertexIds = new int[vertexCount];
        var quantized = new double[vertexCount * 3];
        int tableSize = 1;
        while (tableSize < vertexCount * 2)
            tableSize <<= 1;
        int tableMask = tableSize - 1;
        var table = new int[tableSize];
        int uniqueCount = 0;
        for (int i = 0; i < vertexCount; i++)
        {
            int i3 = 3 * i;
            double qx = Math.Truncate(positions[i3 + 0] * hashMultiplier);
            double qy = Math.Truncate(positions[i3 + 1] * hashMultiplier);
            double qz = Math.Truncate(positions[i3 + 2] * hashMultiplier);
            int slot = (JsMath.imul(ToInt32(qx), 73856093) ^ JsMath.imul(ToInt32(qy), 19349663) ^ JsMath.imul(ToInt32(qz), 83492791)) & tableMask;
            while (true)
            {
                int id = table[slot];
                if (id == 0)
                {
                    int q3 = 3 * uniqueCount;
                    quantized[q3 + 0] = qx;
                    quantized[q3 + 1] = qy;
                    quantized[q3 + 2] = qz;
                    table[slot] = uniqueCount + 1;
                    vertexIds[i] = uniqueCount++;
                    break;
                }
                int qq = 3 * (id - 1);
                if (quantized[qq + 0] == qx && quantized[qq + 1] == qy && quantized[qq + 2] == qz)
                {
                    vertexIds[i] = id - 1;
                    break;
                }
                slot = (slot + 1) & tableMask;
            }
        }
        var bucketOffsets = new int[uniqueCount + 1];
        for (int i = 0; i < vertexCount; i++)
            bucketOffsets[vertexIds[i] + 1]++;
        for (int i = 0; i < uniqueCount; i++)
            bucketOffsets[i + 1] += bucketOffsets[i];
        var bucketFaces = new int[vertexCount];
        var bucketCursors = bucketOffsets[..uniqueCount];
        for (int f = 0; f < faceCount; f++)
        {
            int f3 = 3 * f;
            bucketFaces[bucketCursors[vertexIds[f3 + 0]]++] = f;
            bucketFaces[bucketCursors[vertexIds[f3 + 1]]++] = f;
            bucketFaces[bucketCursors[vertexIds[f3 + 2]]++] = f;
        }
        var normalArray = new Float32Array(vertexCount * 3);
        for (int f = 0; f < faceCount; f++)
        {
            int f3 = 3 * f;
            double nx = faceNormals[f3 + 0], ny = faceNormals[f3 + 1], nz = faceNormals[f3 + 2];
            for (int n = 0; n < 3; n++)
            {
                int i = f3 + n;
                int id = vertexIds[i];
                double sumX = 0, sumY = 0, sumZ = 0;
                for (int k = bucketOffsets[id], end = bucketOffsets[id + 1]; k < end; k++)
                {
                    int o3 = 3 * bucketFaces[k];
                    double ox = faceNormals[o3 + 0], oy = faceNormals[o3 + 1], oz = faceNormals[o3 + 2];
                    if (nx * ox + ny * oy + nz * oz > creaseDot)
                    {
                        sumX += ox;
                        sumY += oy;
                        sumZ += oz;
                    }
                }
                double len = Math.Sqrt(sumX * sumX + sumY * sumY + sumZ * sumZ);
                double invLength = 1 / (len != 0 && !double.IsNaN(len) ? len : 1);
                normalArray[3 * i + 0] = sumX * invLength;
                normalArray[3 * i + 1] = sumY * invLength;
                normalArray[3 * i + 2] = sumZ * invLength;
            }
        }
        resultGeometry.setAttribute("normal", new BufferAttribute(normalArray, 3, false));
        return resultGeometry;
    }

    private static int ToInt32(double d) => double.IsNaN(d) || double.IsInfinity(d) ? 0 : unchecked((int)(long)d);
}
