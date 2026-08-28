namespace SimDM.ArtPipelineLab;

// A single boundary for launching Blender; no job ownership or approval decisions.
public sealed class BlenderPipelineClient(PipelinePaths paths, ProcessRunner runner)
{
    public Task<int> RunAsync(IReadOnlyList<string> arguments, Action<string> log, CancellationToken token)
        => runner.RunAsync(paths.BlenderExecutable, arguments, paths.RepositoryRoot, log, token);
}
