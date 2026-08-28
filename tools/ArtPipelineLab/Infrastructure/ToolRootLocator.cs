using System.Text.Json;
using System.Text.Json.Serialization;

namespace SimDM.ArtPipelineLab;

public static class ToolRootLocator
{
    public static string FindToolRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (Directory.Exists(Path.Combine(directory.FullName, "wwwroot")) &&
                File.Exists(Path.Combine(directory.FullName, "ArtPipelineLab.csproj")))
                return directory.FullName;
            directory = directory.Parent;
        }
        throw new DirectoryNotFoundException("找不到 ArtPipelineLab 工具目录（缺少 wwwroot 或项目文件）。");
    }

}
