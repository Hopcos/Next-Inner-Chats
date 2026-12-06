using Microsoft.Extensions.Options;
using NextChats.Core.Abstractions;
using NextChats.Core.Configuration;

namespace NextChats.Core.Services;

/// <summary>
/// A2A 产出物存储：小文本内联在数据库（A2ATaskRecord.ArtifactText），
/// 大文本落盘并以文件型 Part（url + mediaType + filename）暴露，避免 GetTask 响应过大。
/// </summary>
public interface IA2AArtifactStore
{
    /// <summary>保存文本，返回相对路径（相对进程工作目录）</summary>
    string Save(string taskId, string text);

    /// <summary>读取（相对路径）；不存在返回 null</summary>
    string? Read(string relativePath);

    bool Exists(string relativePath);
}

public sealed class A2AArtifactStore : IA2AArtifactStore
{
    private readonly IOptions<A2AOptions> _options;

    public A2AArtifactStore(IOptions<A2AOptions> options)
    {
        _options = options;
    }

    private string Root => Path.Combine(Directory.GetCurrentDirectory(), _options.Value.ArtifactDirectory);

    public string Save(string taskId, string text)
    {
        Directory.CreateDirectory(Root);
        var name = $"{taskId}.md";
        var full = Path.Combine(Root, name);
        File.WriteAllText(full, text, System.Text.Encoding.UTF8);
        return Path.Combine(_options.Value.ArtifactDirectory, name);
    }

    public string? Read(string relativePath)
    {
        try
        {
            var full = Path.Combine(Directory.GetCurrentDirectory(), relativePath);
            return File.Exists(full) ? File.ReadAllText(full, System.Text.Encoding.UTF8) : null;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    public bool Exists(string relativePath)
        => File.Exists(Path.Combine(Directory.GetCurrentDirectory(), relativePath));
}
