using System.Numerics;
using static PlanetGeneratorCSharp.PlanetMesh;

namespace PlanetGeneratorCSharp;

public class TectonicPlate
{
    public enum BoundaryType
    {
        None,
        Convergent,
        Divergent,
        Transform
    }

    public string Name { get; set; } = string.Empty;
    public int Index { get; set; } = -1;
    public Vector3 Color { get; set; }
    public Vector3 Position { get; set; }
    public CrustType DominantCrust { get; set; }

    /// <summary>
    /// Controls expansion speed (0.15 to 1.0) to create major, minor, and microplates.
    /// </summary>
    public float GrowthWeight { get; set; } = 1.0f;

    public List<int> Faces { get; } = [];

    /// <summary>
    /// Triangle indices belonging to this plate that share an edge with another plate.
    /// </summary>
    public List<int> Boundaries { get; } = [];

    /// <summary>
    /// Indices of distinct neighboring plates that touch this plate.
    /// </summary>
    public HashSet<int> NeighborPlates { get; } = [];

    /// <summary>
    /// Rotation axis scaled by angular speed (radians per simulation unit).
    /// Linear surface velocity at point P is Vector3.Cross(AngularVelocity, P).
    /// </summary>
    public Vector3 AngularVelocity { get; set; }
}