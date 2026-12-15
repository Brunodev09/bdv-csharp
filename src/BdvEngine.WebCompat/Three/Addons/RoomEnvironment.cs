namespace BdvEngine.Three;

/// <summary>
/// three.js r186 <c>RoomEnvironment</c> (examples/jsm/environments): a neutral studio room — a large box seen from inside,
/// six boxes and six emissive area-light panels — for <c>pmremGenerator.fromScene(new RoomEnvironment(), 0.04)</c> →
/// <c>scene.environment</c>.
/// </summary>
public class RoomEnvironment : Scene
{
    public RoomEnvironment()
    {
        name = "RoomEnvironment";
        position.y = -3.5;

        var geometry = new BoxGeometry();
        geometry.deleteAttribute("uv");

        var roomMaterial = new MeshStandardMaterial { side = THREE.BackSide };
        var boxMaterial = new MeshStandardMaterial();

        var mainLight = new PointLight(0xffffff, 900, 28, 2);
        mainLight.position.set(0.418, 16.199, 0.300);
        add(mainLight);

        var room = new Mesh(geometry, roomMaterial);
        room.position.set(-0.757, 13.219, 0.717);
        room.scale.set(31.713, 28.305, 28.591);
        add(room);

        var boxes = new InstancedMesh(geometry, boxMaterial, 6);
        var transform = new Object3D();
        void Box(int i, double px, double py, double pz, double ry, double sx, double sy, double sz)
        {
            transform.position.set(px, py, pz);
            transform.rotation.set(0, ry, 0);
            transform.scale.set(sx, sy, sz);
            transform.updateMatrix();
            boxes.setMatrixAt(i, transform.matrix);
        }
        Box(0, -10.906, 2.009, 1.846, -0.195, 2.328, 7.905, 4.651);
        Box(1, -5.607, -0.754, -0.758, 0.994, 1.970, 1.534, 3.955);
        Box(2, 6.167, 0.857, 7.803, 0.561, 3.927, 6.285, 3.687);
        Box(3, -2.017, 0.018, 6.124, 0.333, 2.002, 4.566, 2.064);
        Box(4, 2.291, -0.756, -2.621, -0.286, 1.546, 1.552, 1.496);
        Box(5, -2.193, -0.369, -5.547, 0.516, 3.875, 3.487, 2.986);
        add(boxes);

        void Light(double intensity, double px, double py, double pz, double sx, double sy, double sz)
        {
            var light = new Mesh(geometry, CreateAreaLightMaterial(intensity));
            light.position.set(px, py, pz);
            light.scale.set(sx, sy, sz);
            add(light);
        }
        Light(50, -16.116, 14.37, 8.208, 0.1, 2.428, 2.739);     // -x right
        Light(50, -16.109, 18.021, -8.207, 0.1, 2.425, 2.751);   // -x left
        Light(17, 14.904, 12.198, -1.832, 0.15, 4.265, 6.331);   // +x
        Light(43, -0.462, 8.89, 14.520, 4.38, 5.441, 0.088);     // +z
        Light(20, 3.235, 11.486, -12.541, 2.5, 2.0, 0.1);        // -z
        Light(100, 0.0, 20.0, 0.0, 1.0, 0.1, 1.0);               // +y
    }

    /// <summary>Disposes the room's geometry and materials.</summary>
    public void dispose()
    {
        var resources = new HashSet<object>();
        traverse(o =>
        {
            if (o is Mesh m)
            {
                resources.Add(m.geometry);
                resources.Add(m.material);
            }
        });
        foreach (var r in resources)
        {
            if (r is BufferGeometry g)
                g.dispose();
            else if (r is Material mt)
                mt.dispose();
        }
    }

    // an emissive-only material (three #31348)
    private static MeshLambertMaterial CreateAreaLightMaterial(double intensity)
        => new()
        {
            color = new Color(0x000000),
            emissive = new Color(0xffffff),
            emissiveIntensity = intensity
        };
}
