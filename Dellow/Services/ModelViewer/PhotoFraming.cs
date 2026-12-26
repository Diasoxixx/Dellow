namespace Dellow.Services.ModelViewer;

/// <summary>
/// Finds out how close the camera can be to a character in its pose. The bones alone say too little about that, because gear
/// can reach much less far than its bones could move it. Can be used from any thread.
/// </summary>
public sealed class PhotoFraming
{
    // The space around the character, as a part of the photo.
    private const float Margin = 1.05f;
    // More points do not change how large a character is.
    private const int MaximumPoints = 30_000;
    // From the feet to the top of the face.
    private const float Waist = 0.52f;
    // As parts of the height of the face.
    private const float NeckBelowFace = 0.2f;
    private const float HairAboveFace = 0.45f;
    private const float HairBesideFace = 0.75f;

    /// <param name="Center"> What the camera turns around. </param>
    /// <param name="Distance"> From where the part fills the photo. </param>
    /// <param name="HalfHeight"> Half of the height that the photo then has at the center. </param>
    private readonly record struct Fit(Vector3 Center, float Distance, float HalfHeight);

    private readonly Vector3[] _points;
    private readonly ViewerBounds _bounds;
    private readonly ViewerBounds? _face;
    // The middle of the feet and the head, and not of a long tail.
    private readonly Vector3 _center;

    /// <param name="pose"> The movement of the bones of the model, or nothing if it stands like it was made. </param>
    public PhotoFraming(ViewerModel model, ReadOnlySpan<Matrix4x4> pose)
    {
        var weapons = model.Weapons.Select(weapon => weapon.Bone).ToHashSet(StringComparer.Ordinal);
        var weaponBones = model.Bones.Index().Where(bone => weapons.Contains(bone.Item)).Select(bone => (ushort)bone.Index).ToHashSet();
        var step = Math.Max(1, model.Meshes.Sum(mesh => mesh.Indices.Length) / MaximumPoints);
        var points = new List<Vector3>();
        var face = new List<Vector3>();
        // Meshes keep the points of parts that are not shown, so only the ones of triangles count.
        foreach (var mesh in model.Meshes)
            for (var i = 0; i < mesh.Indices.Length; i += step)
            {
                var vertex = mesh.Vertices[mesh.Indices[i]];
                if (vertex.Weights.Amounts[0] > 0 && weaponBones.Contains(vertex.Weights.Bones[0]))
                    continue;

                var point = Vector3.Transform(vertex.Position, vertex.Weights.GetMovement(pose));
                points.Add(point);
                if (mesh.Material.Surface == ViewerSurface.Face)
                    face.Add(point);
            }

        _points = [.. points];
        _bounds = _points.Length > 0 ? GetBounds(_points) : model.Bounds;
        _face = face.Count > 0 ? GetBounds(face) : null;
        _center = _points.Length > 0 ? new Vector3(GetMiddle(point => point.X), _bounds.Center.Y, GetMiddle(point => point.Z)) : _bounds.Center;
    }

    /// <param name="aspectRatio"> The width of the photo for a height of one. </param>
    /// <param name="side"> Which of the photos from around the character. All of them have the same distance. </param>
    public ViewerCamera GetCamera(PhotoView view, float aspectRatio, int side = 0)
    {
        var fit = GetFit(view, aspectRatio);
        var target = fit.Center + Vector3.UnitY * (fit.HalfHeight * view.Height);
        return new ViewerCamera(target + GetBackward(view.GetTurn(side), view.Tilt) * (fit.Distance / view.Zoom), target, 1f);
    }

    /// <summary> Turns what someone sees into settings for everyone. </summary>
    /// <param name="sideCount"> Is not part of what can be seen. </param>
    public PhotoView GetView(Vector3 target, float distance, float turn, float tilt, float aspectRatio, int sideCount)
    {
        var parts = _face == null ? [PhotoPart.WholeBody] : Enum.GetValues<PhotoPart>();
        return parts.Select(part =>
        {
            var view = new PhotoView
            {
                Part = part,
                Turn = MathF.IEEERemainder(turn, MathF.PI * 2f),
                Tilt = Math.Clamp(tilt, -PhotoView.MaximumTilt, PhotoView.MaximumTilt),
                SideCount = sideCount
            };
            var fit = GetFit(view, aspectRatio);
            var zoom = fit.Distance / Math.Max(distance, 0.001f);
            var height = (target.Y - fit.Center.Y) / fit.HalfHeight;
            // The one that has to be changed the least fits others the best.
            return (View: view with { Zoom = zoom, Height = height }, Change: MathF.Abs(MathF.Log(zoom)) + MathF.Abs(height));
        }).MinBy(choice => choice.Change).View.GetValid();
    }

    public static Vector3 GetBackward(float turn, float tilt)
        => new(MathF.Sin(turn) * MathF.Cos(tilt), MathF.Sin(tilt), MathF.Cos(turn) * MathF.Cos(tilt));

    private Fit GetFit(PhotoView view, float aspectRatio)
    {
        var part = _face == null ? PhotoPart.WholeBody : view.Part;
        var center = part == PhotoPart.Face && _face is { } face ? face.Center : _center;

        // How far everything reaches in the photo, if the camera would be as far away as the point itself.
        var edge = MathF.Tan(ModelRenderer.FieldOfView / 2f) / Margin;
        var (up, down, aside) = (float.MinValue, float.MinValue, float.MinValue);
        var (cosine, sine) = (MathF.Cos(view.Tilt), MathF.Sin(view.Tilt));
        var shown = _points.Where(point => IsShown(point, part)).ToArray();
        if (shown.Length == 0)
            shown = GetCorners(_bounds);
        for (var side = 0; side < view.SideCount; ++side)
        {
            var backward = GetBackward(view.GetTurn(side), view.Tilt);
            var right = Vector3.Normalize(Vector3.Cross(Vector3.UnitY, backward));
            var upward = Vector3.Cross(backward, right);
            foreach (var point in shown)
            {
                var place = point - center;
                var closer = Vector3.Dot(place, backward) * edge;
                var height = Vector3.Dot(place, upward);
                up = Math.Max(up, height + closer);
                down = Math.Max(down, -height + closer);
                aside = Math.Max(aside, MathF.Abs(Vector3.Dot(place, right)) + closer * aspectRatio);
            }
        }

        // The camera goes up or down until the space above and below is the same.
        var shift = (up - down) / (2f * cosine);
        var reach = Math.Max(up - shift * (cosine + sine * edge), (aside - shift * sine * edge * aspectRatio) / aspectRatio);
        reach = Math.Max(reach, 0.01f);
        return new Fit(center + Vector3.UnitY * shift, reach / edge, reach * Margin);
    }

    private float GetMiddle(Func<Vector3, float> get)
    {
        var values = Array.ConvertAll(_points, point => get(point));
        Array.Sort(values);
        return values[values.Length / 2];
    }

    private bool IsShown(Vector3 point, PhotoPart part)
    {
        if (part == PhotoPart.WholeBody || _face is not { } face)
            return true;
        if (part == PhotoPart.UpperBody)
            return point.Y >= _bounds.Minimum.Y + (face.Maximum.Y - _bounds.Minimum.Y) * Waist;

        var height = face.Maximum.Y - face.Minimum.Y;
        var beside = new Vector2(point.X - face.Center.X, point.Z - face.Center.Z).Length();
        return point.Y >= face.Minimum.Y - height * NeckBelowFace && point.Y <= face.Maximum.Y + height * HairAboveFace
            && beside <= height * HairBesideFace;
    }

    private static ViewerBounds GetBounds(IReadOnlyList<Vector3> points)
        => new(points.Aggregate(Vector3.Min), points.Aggregate(Vector3.Max));

    private static Vector3[] GetCorners(ViewerBounds bounds)
        => Enumerable.Range(0, 8).Select(number => new Vector3((number & 1) == 0 ? bounds.Minimum.X : bounds.Maximum.X,
            (number & 2) == 0 ? bounds.Minimum.Y : bounds.Maximum.Y, (number & 4) == 0 ? bounds.Minimum.Z : bounds.Maximum.Z)).ToArray();
}
