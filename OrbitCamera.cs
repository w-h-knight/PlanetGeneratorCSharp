using System.Numerics;
using Silk.NET.Input;

namespace PlanetGeneratorCSharp;

public class OrbitCamera
{
    public Vector3 Position { get; set; }
    public Vector3 Center { get; set; } = Vector3.Zero;
    public Vector3 Up { get; } = Vector3.UnitY;

    public float FovDegrees { get; set; } = 45.0f;
    public float NearPlane { get; set; } = 0.1f;
    public float FarPlane { get; set; } = 1000.0f;
    public float AspectRatio { get; set; } = 16f / 9f;

    public bool AutoRotate { get; set; } = false;
    public float AutoRotateSpeed { get; set; } = 2.0f;
    public float UserRotateSpeed { get; set; } = 1.0f;
    public float UserZoomSpeed { get; set; } = 1.0f;
    public float UserPanSpeed { get; set; } = 0.25f;

    public float MinDistance { get; set; } = 10.0f;
    public float MaxDistance { get; set; } = 600.0f;

    private float _phiDelta;
    private float _thetaDelta;
    private float _scale = 1.0f;

    private bool _isRotating;
    private bool _isPanning;
    private Vector2 _lastMousePos;

    private const float Eps = 0.0001f;
    private const float PixelsPerRound = 1800.0f;

    public OrbitCamera(Vector3 startPosition)
    {
        Position = startPosition;
    }

    public Matrix4x4 GetViewMatrix() => Matrix4x4.CreateLookAt(Position, Center, Up);

    public Matrix4x4 GetProjectionMatrix() =>
        Matrix4x4.CreatePerspectiveFieldOfView(
            FovDegrees * (MathF.PI / 180.0f),
            AspectRatio,
            NearPlane,
            FarPlane);

    public void OnMouseDown(MouseButton button, Vector2 pos, bool uiCaptured)
    {
        if (uiCaptured) return;
        _lastMousePos = pos;
        if (button == MouseButton.Left) _isRotating = true;
        else if (button == MouseButton.Right) _isPanning = true;
    }

    public void OnMouseUp(MouseButton button)
    {
        if (button == MouseButton.Left) _isRotating = false;
        else if (button == MouseButton.Right) _isPanning = false;
    }

    public void OnMouseMove(Vector2 pos)
    {
        Vector2 delta = pos - _lastMousePos;
        _lastMousePos = pos;

        if (_isRotating)
        {
            _thetaDelta -= 2.0f * MathF.PI * delta.X / PixelsPerRound * UserRotateSpeed;
            _phiDelta -= 2.0f * MathF.PI * delta.Y / PixelsPerRound * UserRotateSpeed;
        }
        else if (_isPanning)
        {
            Vector3 forward = Vector3.Normalize(Center - Position);
            Vector3 right = Vector3.Normalize(Vector3.Cross(forward, Up));
            Vector3 camUp = Vector3.Cross(right, forward);

            Vector3 panOffset = (-right * delta.X + camUp * delta.Y) * UserPanSpeed;
            Position += panOffset;
            Center += panOffset;
        }
    }

    public void OnMouseWheel(float scrollY, bool uiCaptured)
    {
        if (uiCaptured) return;
        float zoomScale = MathF.Pow(0.95f, UserZoomSpeed);
        if (scrollY > 0) _scale *= zoomScale;
        else if (scrollY < 0) _scale /= zoomScale;
    }

    public void Update(double deltaTime)
    {
        if (AutoRotate)
        {
            _thetaDelta -= 2.0f * MathF.PI / 60.0f * AutoRotateSpeed * (float)deltaTime;
        }

        Vector3 offset = Position - Center;

        float theta = MathF.Atan2(offset.X, offset.Z);
        float phi = MathF.Atan2(MathF.Sqrt(offset.X * offset.X + offset.Z * offset.Z), offset.Y);

        theta += _thetaDelta;
        phi += _phiDelta;
        phi = Math.Clamp(phi, Eps, MathF.PI - Eps);

        float radius = Math.Clamp(offset.Length() * _scale, MinDistance, MaxDistance);

        offset.X = radius * MathF.Sin(phi) * MathF.Sin(theta);
        offset.Y = radius * MathF.Cos(phi);
        offset.Z = radius * MathF.Sin(phi) * MathF.Cos(theta);

        Position = Center + offset;

        _thetaDelta = 0f;
        _phiDelta = 0f;
        _scale = 1.0f;
    }
}