using System.Collections.Specialized;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Windows.Threading;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using StickyHomeworks.Models;

namespace StickyHomeworks.Services;

public class ProfileService : IHostedService, INotifyPropertyChanged
{
    /// <summary>写盘失败后的重试间隔。</summary>
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(2);

    private Profile _profile = new();
    private readonly SettingsService _settingsService;
    private readonly ILogger<ProfileService> _logger;
    private readonly Dispatcher _dispatcher;

    private Profile? _subscribedProfile;
    private PropertyChangedEventHandler? _profileHandler;
    private readonly PropertyChangedEventHandler _homeworkHandler;
    private NotifyCollectionChangedEventHandler? _homeworksHandler;
    private readonly HashSet<Homework> _trackedHomeworks = new();

    private DispatcherOperation? _saveOperation;
    private DispatcherTimer? _retryTimer;

    /// <summary>有尚未写盘的改动。</summary>
    private bool _isDirty;

    /// <summary>正在写盘（防止重入）。</summary>
    private bool _isSaving;

    public event EventHandler? ProfileSaved;

    public ProfileService(IHostApplicationLifetime applicationLifetime, SettingsService settingsService, ILogger<ProfileService> logger)
    {
        _settingsService = settingsService;
        _logger = logger;
        _dispatcher = Dispatcher.CurrentDispatcher;
        _homeworkHandler = (sender, args) => ScheduleSave();
        LoadProfile();
        SubscribeProfile();
    }

    private void SubscribeProfile()
    {
        if (_subscribedProfile != null)
        {
            if (_profileHandler != null)
                _subscribedProfile.PropertyChanged -= _profileHandler;

            if (_homeworksHandler != null)
            {
                _subscribedProfile.Homeworks.CollectionChanged -= _homeworksHandler;
                _subscribedProfile.ExpiredHomeworks.CollectionChanged -= _homeworksHandler;
            }
        }

        _subscribedProfile = Profile;
        _profileHandler = (sender, args) => ScheduleSave();
        _subscribedProfile.PropertyChanged += _profileHandler;

        TrackHomeworks();
    }

    /// <summary>
    /// 跟踪作业集合的增删以及每条作业自身的属性变化。
    /// 没有这层跟踪时，只有少数几个 UI 操作会写盘，
    /// 其余改动（例如恢复被清理的作业、编辑正文）在异常退出时就会丢失。
    /// </summary>
    private void TrackHomeworks()
    {
        if (_homeworksHandler != null)
        {
            Profile.Homeworks.CollectionChanged -= _homeworksHandler;
            Profile.ExpiredHomeworks.CollectionChanged -= _homeworksHandler;
        }

        _homeworksHandler = OnHomeworksCollectionChanged;
        Profile.Homeworks.CollectionChanged += _homeworksHandler;
        Profile.ExpiredHomeworks.CollectionChanged += _homeworksHandler;

        TrackHomeworkItems();
    }

    private void OnHomeworksCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        TrackHomeworkItems();
        ScheduleSave();
    }

    private void TrackHomeworkItems()
    {
        var currentHomeworks = Profile.Homeworks.Concat(Profile.ExpiredHomeworks).ToHashSet();

        foreach (var homework in _trackedHomeworks.Except(currentHomeworks).ToList())
        {
            homework.PropertyChanged -= _homeworkHandler;
            _trackedHomeworks.Remove(homework);
        }

        foreach (var homework in currentHomeworks.Except(_trackedHomeworks).ToList())
        {
            homework.PropertyChanged += _homeworkHandler;
            _trackedHomeworks.Add(homework);
        }
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken)
    {
        FlushPendingSave();
        return Task.CompletedTask;
    }

    private static string ProfilePath => Path.GetFullPath("./Profile.json");

    public void LoadProfile()
    {
        var path = ProfilePath;
        if (!File.Exists(path))
        {
            _logger.LogInformation("未找到 Profile.json，使用默认配置: {Path}", path);
            return;
        }

        if (TryLoadProfile(path, out var loaded, out var loadError))
        {
            _logger.LogInformation("已加载 Profile.json: {Path} 共 {HomeworkCount} 条作业", path, loaded!.Homeworks.Count);
            Profile = loaded;
            return;
        }

        _logger.LogWarning(loadError, "Profile.json 无法读取或已损坏，将尝试恢复: {Path}", path);

        foreach (var candidate in GetRecoveryCandidates(path))
        {
            if (!TryLoadProfile(candidate, out var recovered, out var recoveryError))
            {
                _logger.LogDebug(recoveryError, "跳过无效的 Profile 恢复候选文件: {Path}", candidate);
                continue;
            }

            PreserveCorruptProfile(path);
            Profile = recovered!;
            _logger.LogWarning("已从恢复文件加载 Profile: {RecoveryPath}", candidate);
            // 立即把恢复结果写回主文件，下一次启动不再依赖恢复候选文件。
            SaveProfile();
            return;
        }

        PreserveCorruptProfile(path);
        _logger.LogError("Profile.json 已损坏且没有可用备份，使用默认配置并重建文件: {Path}", path);
        // 即使没有备份，也要重建一个合法配置，保证程序可以正常启动。
        SaveProfile();
    }

    private static bool TryLoadProfile(string path, out Profile? profile, out Exception? error)
    {
        profile = null;
        error = null;

        try
        {
            var bytes = File.ReadAllBytes(path);
            if (bytes.Length == 0)
                throw new JsonException("Profile.json 为空");

            // 允许文件末尾残留的空字节，但首字节仍必须是 JSON 内容，避免把整文件损坏误当成空配置。
            var json = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true)
                .GetString(bytes)
                .TrimStart('\uFEFF', ' ', '\t', '\r', '\n');
            if (json.Length == 0 || json[0] == '\0')
                throw new JsonException("Profile.json 为空或只包含无效空字节");

            json = json.TrimEnd('\0', ' ', '\t', '\r', '\n');
            profile = JsonSerializer.Deserialize<Profile>(json)
                      ?? throw new JsonException("Profile.json 反序列化结果为空");
            NormalizeProfile(profile);
            return true;
        }
        catch (Exception ex)
        {
            error = ex;
            return false;
        }
    }

    private static void NormalizeProfile(Profile profile)
    {
        // 兼容旧版或手工修改后把集合写成 null 的 Profile.json。
        profile.Homeworks ??= new();
        profile.ExpiredHomeworks ??= new();
    }

    private static IEnumerable<string> GetRecoveryCandidates(string path)
    {
        yield return path + ".tmp";
        yield return path + ".bak";

        var backupDirectory = Path.Combine(Path.GetDirectoryName(path) ?? ".", "backups");
        if (!Directory.Exists(backupDirectory))
            yield break;

        foreach (var backup in Directory.EnumerateFiles(backupDirectory, "profile_*.json")
                     .OrderByDescending(File.GetLastWriteTimeUtc))
        {
            yield return backup;
        }
    }

    private void PreserveCorruptProfile(string path)
    {
        if (!File.Exists(path))
            return;

        var quarantinePath = $"{path}.corrupt-{DateTime.Now:yyyyMMdd-HHmmssfff}-{Guid.NewGuid():N}";
        try
        {
            File.Move(path, quarantinePath);
            _logger.LogWarning("已保留损坏的 Profile.json: {QuarantinePath}", quarantinePath);
        }
        catch (Exception moveError)
        {
            // 文件被其他进程短暂占用时，尽量先复制一份；即使删除失败也不能阻止程序启动。
            try
            {
                File.Copy(path, quarantinePath, overwrite: false);
                _logger.LogWarning(moveError, "无法移动损坏的 Profile.json，已复制到: {QuarantinePath}", quarantinePath);
            }
            catch (Exception copyError)
            {
                _logger.LogWarning(copyError, "无法保留损坏的 Profile.json: {Path}", path);
            }
        }
    }

    public List<Homework> CleanupOutdated()
    {
        var useDelayed = _settingsService.Settings.DelayedCleanupEnabled && _settingsService.Settings.Autooutwork;

        var rm = Profile.Homeworks.Where(i =>
            i.DueTime.Date < DateTime.Today.Date &&
            (!useDelayed || (i.FirstExpiredShowTime.HasValue && i.FirstExpiredShowTime.Value.Date < DateTime.Today.Date))).ToList();

        foreach (var homework in rm)
        {
            if (!Profile.ExpiredHomeworks.Contains(homework))
                Profile.ExpiredHomeworks.Add(homework);
            Profile.Homeworks.Remove(homework);
        }
        if (rm.Count > 0)
        {
            var details = string.Join(", ", rm.Select(h => $"{h.Subject ?? "(无科目)"}(截止:{h.DueTime:yyyy-MM-dd})"));
            _logger.LogInformation("清理了 {Count} 条过期作业: {Details}", rm.Count, details);
            // 清理结果必须立刻落盘：否则下一次启动还是读到旧文件，
            // 会再次执行同样的清理，用户看到的就是「每次启动都清一遍」。
            SaveProfile();
        }
        return rm;
    }

    public List<Homework> RecoverExpiredHomeworks()
    {
        var expired = Profile.ExpiredHomeworks.ToList();

        foreach (var homework in expired)
        {
            homework.DueTime = DateTime.Today;
            homework.FirstExpiredShowTime = null;
            if (!Profile.Homeworks.Contains(homework))
                Profile.Homeworks.Add(homework);
        }

        Profile.ExpiredHomeworks.Clear();

        if (expired.Count > 0)
            SaveProfile();

        return expired;
    }

    public List<Homework> GetExpiredHomeworks() => Profile.Homeworks.Where(i => i.DueTime.Date < DateTime.Today.Date).ToList();

    /// <summary>
    /// 立即把当前 Profile 写盘。
    /// 全部在 UI 线程上执行：不能在线程池线程上枚举 UI 绑定的 ObservableCollection，
    /// 否则打字时并发改动会抛「集合已修改」，异常被吞掉后这次改动就再也不会落盘。
    /// </summary>
    public void SaveProfile()
    {
        if (_isSaving)
        {
            // 保存进行中又有改动到达：标回 dirty，这次保存结束后会再存一次。
            _isDirty = true;
            return;
        }

        _isSaving = true;
        _isDirty = false;
        var succeeded = false;
        try
        {
            var path = ProfilePath;
            var json = JsonSerializer.Serialize(Profile);

            WriteProfileAtomically(path, json);

            _logger.LogInformation("写入 Profile.json: {Path} 作业数: {Count}", path, Profile.Homeworks.Count);
            ProfileSaved?.Invoke(this, EventArgs.Empty);
            succeeded = true;
        }
        catch (Exception ex)
        {
            _isDirty = true;
            _logger.LogError(ex, "写入 Profile.json 失败");
        }
        finally
        {
            _isSaving = false;
        }

        if (!succeeded)
            ScheduleRetry();
        else if (_isDirty)
            ScheduleSave();
    }

    private static void WriteProfileAtomically(string path, string json)
    {
        var tempPath = path + ".tmp";
        var encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

        // 主文件始终保持不动，先把完整 JSON 写入临时文件并刷到磁盘。
        using (var stream = new FileStream(
                   tempPath,
                   FileMode.Create,
                   FileAccess.Write,
                   FileShare.None,
                   bufferSize: 4096,
                   options: FileOptions.WriteThrough))
        using (var writer = new StreamWriter(stream, encoding, bufferSize: 4096, leaveOpen: true))
        {
            writer.Write(json);
            writer.Flush();
            stream.Flush(flushToDisk: true);
        }

        if (File.Exists(path))
        {
            try
            {
                // 同一卷内替换目标文件，避免目标先被截断成空文件。
                File.Replace(tempPath, path, destinationBackupFileName: null, ignoreMetadataErrors: true);
            }
            catch (PlatformNotSupportedException)
            {
                // 仅为非 Windows 平台保留退化路径；本项目正式运行环境是 Windows。
                File.Move(tempPath, path, overwrite: true);
            }
            catch (FileNotFoundException) when (!File.Exists(path))
            {
                File.Move(tempPath, path);
            }
        }
        else
        {
            File.Move(tempPath, path);
        }
    }

    /// <summary>
    /// 标记有改动，并在当前 UI 调度轮次空闲时合并写盘（同一轮的多次改动只写一次）。
    /// 不再使用线程池 Timer：全部在 UI 线程上调度，避免与输入并发时的竞争。
    /// </summary>
    private void ScheduleSave()
    {
        _isDirty = true;

        if (_saveOperation != null && _saveOperation.Status == DispatcherOperationStatus.Pending)
            return;

        _saveOperation = _dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(FlushPendingSave));
    }

    /// <summary>写盘失败后稍后重试（只要 dirty 还在）。</summary>
    private void ScheduleRetry()
    {
        if (_retryTimer == null)
        {
            _retryTimer = new DispatcherTimer(RetryDelay, DispatcherPriority.Background, (_, _) =>
            {
                _retryTimer?.Stop();
                if (_isDirty)
                    FlushPendingSave();
            }, _dispatcher);
        }

        _retryTimer.Stop();
        _retryTimer.Start();
    }

    /// <summary>
    /// 立即写盘（若有待写入的改动）。退出前必须调用，否则最后一次改动会丢失。
    /// </summary>
    public void FlushPendingSave()
    {
        _saveOperation = null;
        if (_isDirty)
            SaveProfile();
    }

    public Profile Profile
    {
        get => _profile;
        set
        {
            if (Equals(value, _profile)) return;
            _profile = value;
            OnPropertyChanged();
            SubscribeProfile();
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    protected virtual void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}
