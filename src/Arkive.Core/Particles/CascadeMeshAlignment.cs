using System.Numerics;

namespace Arkive.Core.Particles;

// ParticleModuleTypeDataMesh uses UE X as the nose, Y as the side and Z as up.
// Mesh pre-rotation is already baked into the local vertices. Do this last,
// when packing a view, so orbiting and scrubbing never mutate the simulation.
internal readonly struct CascadeMeshAlignment
{
    private enum Aim { None, Camera, Locked, Velocity, Spin, Upright }
    private enum Secondary { None, Up, Down, Side, OppositeSide }
    private readonly Aim _aim;
    private readonly Vector3 _axis;
    private readonly Secondary _secondary;
    private readonly bool _spin;
    public bool Enabled => _aim != Aim.None;

    private CascadeMeshAlignment(Aim aim, Vector3 axis, Secondary secondary, bool spin = false) =>
        (_aim, _axis, _secondary, _spin) = (aim, axis, secondary, spin);

    public static CascadeMeshAlignment Read(bool specific, bool camera, string? option,
        string? locked, string? alignment, bool spin)
    {
        var axis = locked switch
        {
            "epal_x" => Vector3.UnitX, "epal_negative_x" => -Vector3.UnitX,
            "epal_y" => Vector3.UnitZ, "epal_negative_y" => -Vector3.UnitZ,
            "epal_z" => Vector3.UnitY, "epal_negative_z" => -Vector3.UnitY,
            _ => default // EPAL_Rotate_* only applies to sprites.
        };
        if (camera)
        {
            var mode = option switch
            {
                "lockedaxis_zaxisfacing" or "lockedaxis_negativezaxisfacing" or
                    "lockedaxis_yaxisfacing" or "lockedaxis_negativeyaxisfacing" => Aim.Locked,
                "velocityaligned_zaxisfacing" or "velocityaligned_negativezaxisfacing" or
                    "velocityaligned_yaxisfacing" or "velocityaligned_negativeyaxisfacing" => Aim.Velocity,
                _ => Aim.Camera
            };
            var secondary = option switch
            {
                "xaxisfacing_zup" or "lockedaxis_zaxisfacing" or "velocityaligned_zaxisfacing" => Secondary.Up,
                "xaxisfacing_negativezup" or "lockedaxis_negativezaxisfacing" or "velocityaligned_negativezaxisfacing" => Secondary.Down,
                "xaxisfacing_yup" or "lockedaxis_yaxisfacing" or "velocityaligned_yaxisfacing" => Secondary.Side,
                "xaxisfacing_negativeyup" or "lockedaxis_negativeyaxisfacing" or "velocityaligned_negativeyaxisfacing" => Secondary.OppositeSide,
                _ => Secondary.None
            };
            return new(mode, axis == default ? Vector3.UnitX : axis, secondary, spin);
        }
        if (axis != default) return new(Aim.Locked, axis, Secondary.None, true);
        if (!specific) return default;
        return new(alignment switch
        {
            "psma_meshfacecamerawithspin" => Aim.Spin,
            "psma_meshfacecamerawithlockedaxis" => Aim.Upright,
            _ => Aim.Camera
        }, default, Secondary.Up);
    }

    public Quaternion Turn(Vector3 toEye, Vector3 velocity, float rotation)
    {
        var eye = Unit(toEye, Vector3.UnitX);
        var forward = _aim switch
        {
            Aim.Locked => _axis,
            Aim.Velocity => Unit(velocity, Vector3.UnitX),
            Aim.Upright => Unit(new(eye.X, 0, eye.Z), Vector3.UnitX),
            _ => eye
        };
        if (_secondary == Secondary.None)
        {
            // Shortest arc from X. The anti-parallel case has no unique solution.
            var q = forward.X < -.999999f ? new Quaternion(0, 1, 0, 0) :
                Quaternion.Normalize(new(Vector3.Cross(Vector3.UnitX, forward), 1 + forward.X));
            return rotation == 0 ? q : Quaternion.CreateFromAxisAngle(forward, rotation) * q;
        }

        var reference = _aim is Aim.Locked or Aim.Velocity ? eye : Vector3.UnitY;
        if (MathF.Abs(Vector3.Dot(reference, forward)) > .999999f)
            reference = MathF.Abs(forward.Y) < .99f ? Vector3.UnitY : Vector3.UnitZ;
        if (_secondary is Secondary.Down or Secondary.OppositeSide) reference = -reference;
        var side = Vector3.Normalize(Vector3.Cross(forward, reference));
        var up = Vector3.Cross(side, forward);
        if (_secondary is Secondary.Side or Secondary.OppositeSide) (up, side) = (-side, up);
        var frame = Quaternion.CreateFromRotationMatrix(new(
            forward.X, forward.Y, forward.Z, 0,
            up.X, up.Y, up.Z, 0,
            side.X, side.Y, side.Z, 0,
            0, 0, 0, 1));
        if (rotation == 0) return frame;
        var axis = _aim == Aim.Spin ? side : _spin || _aim == Aim.Upright ? forward : eye;
        return Quaternion.CreateFromAxisAngle(axis, rotation) * frame;
    }

    private static Vector3 Unit(Vector3 v, Vector3 fallback) =>
        v.LengthSquared() is > 1e-16f and < float.PositiveInfinity ? Vector3.Normalize(v) : fallback;
}
