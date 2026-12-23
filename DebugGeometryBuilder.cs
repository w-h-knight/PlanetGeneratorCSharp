using System.Numerics;

namespace PlanetGeneratorCSharp;

public class DebugGeometryBuilder
{
    public List<float> LineVertices { get; } = []; // x, y, z, r, g, b

    public void AddLine(Vector3 start, Vector3 end, Vector3 color)
    {
        LineVertices.Add(start.X); LineVertices.Add(start.Y); LineVertices.Add(start.Z);
        LineVertices.Add(color.X); LineVertices.Add(color.Y); LineVertices.Add(color.Z);

        LineVertices.Add(end.X); LineVertices.Add(end.Y); LineVertices.Add(end.Z);
        LineVertices.Add(color.X); LineVertices.Add(color.Y); LineVertices.Add(color.Z);
    }

    public void AddSphereMarker(float size, Vector3 color, Vector3 center)
    {
        Vector3 dx = new(size, 0, 0);
        Vector3 dy = new(0, size, 0);
        Vector3 dz = new(0, 0, size);

        AddLine(center - dx, center + dx, color);
        AddLine(center - dy, center + dy, color);
        AddLine(center - dz, center + dz, color);
        AddLine(center + dx, center + dy, color);
        AddLine(center + dy, center - dx, color);
        AddLine(center - dx, center - dy, color);
        AddLine(center - dy, center + dx, color);
    }

}
