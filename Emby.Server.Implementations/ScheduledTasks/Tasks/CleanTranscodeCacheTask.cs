using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Globalization;
using MediaBrowser.Model.Tasks;

namespace Emby.Server.Implementations.ScheduledTasks.Tasks;

/// <summary>
/// Deletes cached transcodes that are expired or exceed the size limit.
/// </summary>
public class CleanTranscodeCacheTask : IScheduledTask, IConfigurableScheduledTask
{
    private readonly ITranscodeCache _transcodeCache;
    private readonly ILocalizationManager _localization;

    /// <summary>
    /// Initializes a new instance of the <see cref="CleanTranscodeCacheTask"/> class.
    /// </summary>
    /// <param name="transcodeCache">Instance of the <see cref="ITranscodeCache"/> interface.</param>
    /// <param name="localization">Instance of the <see cref="ILocalizationManager"/> interface.</param>
    public CleanTranscodeCacheTask(ITranscodeCache transcodeCache, ILocalizationManager localization)
    {
        _transcodeCache = transcodeCache;
        _localization = localization;
    }

    /// <inheritdoc />
    public string Name => _localization.GetLocalizedString("TaskCleanTranscodeCache");

    /// <inheritdoc />
    public string Description => _localization.GetLocalizedString("TaskCleanTranscodeCacheDescription");

    /// <inheritdoc />
    public string Category => _localization.GetLocalizedString("TasksMaintenanceCategory");

    /// <inheritdoc />
    public string Key => "CleanTranscodeCache";

    /// <inheritdoc />
    public bool IsHidden => false;

    /// <inheritdoc />
    public bool IsEnabled => true;

    /// <inheritdoc />
    public bool IsLogged => false;

    /// <inheritdoc />
    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
    {
        yield return new TaskTriggerInfo
        {
            Type = TaskTriggerInfoType.IntervalTrigger,
            IntervalTicks = TimeSpan.FromHours(1).Ticks
        };
    }

    /// <inheritdoc />
    public Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        _transcodeCache.EnforceLimits();
        progress.Report(100);
        return Task.CompletedTask;
    }
}
