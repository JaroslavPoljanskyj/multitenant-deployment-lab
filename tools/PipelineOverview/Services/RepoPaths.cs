namespace PipelineOverview.Services;

public static class RepoPaths
{
    public static string Root { get; } = Find();

    private static string Find()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "MultitenantDeploymentLab.slnx")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName
            ?? throw new InvalidOperationException("Nepodařilo se najít kořen repozitáře (MultitenantDeploymentLab.slnx).");
    }
}
