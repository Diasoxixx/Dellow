namespace Dellow.Services.SnapshotManager;

public interface IGPoseService : IDisposable
{
    event Action? GPoseExited;
}