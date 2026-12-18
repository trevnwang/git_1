using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MbdGitTool.Core.Contracts;

namespace MbdGitTool.Host.Services;

internal sealed record ReviewedPullItem(PullPreflightItem Preflight, string? Strategy);

internal sealed class PullReviewService : IDisposable
{
    private const int MaxReviews = 16;
    private readonly object _sync = new();
    private readonly Dictionary<string, Review> _reviews = new(StringComparer.Ordinal);
    private readonly SnapshotService _snapshots;
    private readonly RepoActionService _actions;
    private readonly JobEngine _jobs;
    private readonly CancellationToken _lifetime;
    private bool _disposed;

    public PullReviewService(SnapshotService snapshots, RepoActionService actions, JobEngine jobs, CancellationToken lifetime)
    {
        _snapshots = snapshots;
        _actions = actions;
        _jobs = jobs;
        _lifetime = lifetime;
    }

    public CommandResult Begin(BeginPullReviewParams parameters)
    {
        if (parameters.ComponentIds is null || parameters.ComponentIds.Count == 0)
            return CommandResult.Failure(BridgeErrorCodes.InvalidArgument, "必须显式选择组件");
        var components = new List<string>();
        foreach (var value in parameters.ComponentIds)
        {
            var component = value?.Trim();
            if (string.IsNullOrEmpty(component))
                return CommandResult.Failure(BridgeErrorCodes.InvalidArgument, "组件 ID 不能为空");
            if (!components.Contains(component, StringComparer.OrdinalIgnoreCase)) components.Add(component);
        }
        if (components.Count > JobEngine.MaxBatchComponents)
            return CommandResult.Failure(BridgeErrorCodes.InvalidArgument, $"单次最多预检 {JobEngine.MaxBatchComponents} 个组件");

        var types = new List<string>();
        if (parameters.RepoTypes is null || parameters.RepoTypes.Count == 0)
            types.AddRange(RepoResolver.RepoTypes);
        else
        {
            foreach (var value in parameters.RepoTypes)
            {
                if (!RepoResolver.TryNormalizeRepoType(value, out var type))
                    return CommandResult.Failure(BridgeErrorCodes.InvalidArgument, "仓库类型无效");
                if (!types.Contains(type, StringComparer.Ordinal)) types.Add(type);
            }
        }

        lock (_sync)
        {
            if (_disposed || _lifetime.IsCancellationRequested)
                return CommandResult.Failure(BridgeErrorCodes.ActionNotAllowed, "应用正在关闭，无法开始预检");
            foreach (var id in _reviews.Where(pair => pair.Value.Status is "CANCELED" or "SUBMITTED")
                .Select(pair => pair.Key).ToArray())
            {
                _reviews.Remove(id);
            }
            if (_reviews.Count >= MaxReviews)
                return CommandResult.Failure(BridgeErrorCodes.ActionNotAllowed, "预检会话过多，请先完成或停止已有预检");
            var review = new Review(
                Guid.NewGuid().ToString("N"),
                components.SelectMany(component => types.Select(type => (component, type))).ToArray(),
                CancellationTokenSource.CreateLinkedTokenSource(_lifetime));
            _reviews.Add(review.Id, review);
            review.Work = Task.Run(() => PrepareAsync(review));
            return CommandResult.Success(new { reviewId = review.Id });
        }
    }

    public CommandResult Get(GetPullReviewParams parameters)
    {
        var offset = parameters.Offset ?? 0;
        var limit = parameters.Limit ?? 50;
        if (offset < 0 || limit is < 1 or > 100)
            return CommandResult.Failure(BridgeErrorCodes.InvalidArgument, "PULL 预检分页参数无效");
        lock (_sync)
        {
            if (!TryFind(parameters.ReviewId, out var review, out var error)) return error!;
            if (review.Status == "SUBMITTED")
                return CommandResult.Failure(BridgeErrorCodes.ActionNotAllowed, "PULL 已提交，请在任务中心查看");
            var rows = review.Status == "READY"
                ? review.Items.Where(item => item.State is "DIVERGED" or "FAILED").ToArray()
                : Array.Empty<PullPreflightItem>();
            if (offset > rows.Length)
                return CommandResult.Failure(BridgeErrorCodes.InvalidArgument, "PULL 预检分页偏移超出范围");
            var page = rows.Skip(offset).Take(limit).Select(item => new
            {
                item.ComponentId,
                item.RepoType,
                item.RepoName,
                item.Branch,
                item.LocalHead,
                item.RemoteHead,
                item.State,
                item.ErrorCode,
                item.Message
            }).ToArray();
            var end = offset + page.Length;
            return CommandResult.Success(new
            {
                status = review.Status,
                completed = review.Completed,
                targetTotal = review.Targets.Length,
                items = page,
                total = rows.Length,
                nextOffset = end < rows.Length ? (int?)end : null,
                message = review.Message
            });
        }
    }

    public CommandResult SetChoices(SetPullReviewChoicesParams parameters)
    {
        if (parameters.Decisions is null || parameters.Decisions.Count == 0)
            return CommandResult.Failure(BridgeErrorCodes.InvalidArgument, "PULL 策略选择不能为空");
        lock (_sync)
        {
            if (!TryFind(parameters.ReviewId, out var review, out var error)) return error!;
            if (review.Status != "READY")
                return CommandResult.Failure(BridgeErrorCodes.ActionNotAllowed, "PULL 预检尚未完成或已结束");
            var pending = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var decision in parameters.Decisions)
            {
                if (decision is null || string.IsNullOrWhiteSpace(decision.ComponentId)
                    || !RepoResolver.TryNormalizeRepoType(decision.RepoType, out var type)
                    || decision.Strategy is not ("MERGE" or "REBASE"))
                    return CommandResult.Failure(BridgeErrorCodes.InvalidArgument, "PULL 策略必须为 MERGE 或 REBASE");
                var key = Key(decision.ComponentId.Trim(), type);
                if (!review.Items.Any(item => item.State == "DIVERGED" && Key(item.ComponentId, item.RepoType).Equals(key, StringComparison.OrdinalIgnoreCase))
                    || !pending.TryAdd(key, decision.Strategy))
                    return CommandResult.Failure(BridgeErrorCodes.InvalidArgument, "策略包含重复或非分叉仓库");
            }
            foreach (var pair in pending) review.Choices[pair.Key] = pair.Value;
            return CommandResult.Success(new { saved = true });
        }
    }

    public CommandResult Execute(PullReviewIdParams parameters)
    {
        lock (_sync)
        {
            if (!TryFind(parameters.ReviewId, out var review, out var error)) return error!;
            if (review.Status != "READY")
                return CommandResult.Failure(BridgeErrorCodes.ActionNotAllowed, "PULL 预检未完成、已停止或已提交");
            if (review.Items.Any(item => item.State == "DIVERGED" && !review.Choices.ContainsKey(Key(item.ComponentId, item.RepoType))))
                return CommandResult.Failure(BridgeErrorCodes.ConfirmRequired, "请为每个分叉仓选择 Merge 或 Rebase");
            var items = review.Items.Select(item => new ReviewedPullItem(item,
                item.State == "DIVERGED" ? review.Choices[Key(item.ComponentId, item.RepoType)]
                    : item.State == "FAST_FORWARD" ? "FF" : null)).ToArray();
            var result = _jobs.SubmitReviewedPull(items);
            if (result.Ok) review.Status = "SUBMITTED";
            return result;
        }
    }

    public IReadOnlyList<string>? GetTargetComponentIds(string? reviewId)
    {
        lock (_sync)
        {
            if (!TryFind(reviewId, out var review, out _)) return null;
            return review.Targets.Select(target => target.Component)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
    }

    public async Task<CommandResult> CancelAsync(PullReviewIdParams parameters, CancellationToken cancellationToken)
    {
        Review review;
        lock (_sync)
        {
            if (!TryFind(parameters.ReviewId, out review!, out var error)) return error!;
            if (review.Status == "SUBMITTED")
                return CommandResult.Failure(BridgeErrorCodes.ActionNotAllowed, "PULL 已提交，请在任务中心查看或取消");
            review.Status = "CANCELED";
        }
        review.Cancellation.Cancel();
        await review.Work.WaitAsync(cancellationToken).ConfigureAwait(false);
        return CommandResult.Success(new { canceled = true });
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        Review[] reviews;
        lock (_sync)
        {
            reviews = _reviews.Values.Where(review => review.Status == "PREPARING").ToArray();
            foreach (var review in reviews) review.Status = "CANCELED";
        }
        foreach (var review in reviews) review.Cancellation.Cancel();
        await Task.WhenAll(reviews.Select(review => review.Work)).WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    public void Dispose()
    {
        Review[] reviews;
        lock (_sync)
        {
            _disposed = true;
            reviews = _reviews.Values.ToArray();
            foreach (var review in reviews)
                if (review.Status == "PREPARING") review.Status = "CANCELED";
        }
        foreach (var review in reviews) review.Cancellation.Cancel();
    }

    private async Task PrepareAsync(Review review)
    {
        try
        {
            await _snapshots.RefreshAsync(review.Cancellation.Token).ConfigureAwait(false);
            var index = _snapshots.Index;
            foreach (var (componentId, repoType) in review.Targets)
            {
                review.Cancellation.Token.ThrowIfCancellationRequested();
                index.TryGetRepo(componentId, repoType, out var repo);
                var item = await _actions.ReviewPullAsync(componentId, repoType, repo, review.Cancellation.Token)
                    .ConfigureAwait(false);
                lock (_sync)
                {
                    if (review.Status != "PREPARING") return;
                    review.Items.Add(item);
                    review.Completed++;
                }
            }
            lock (_sync)
                if (review.Status == "PREPARING") review.Status = "READY";
        }
        catch (OperationCanceledException) when (review.Cancellation.IsCancellationRequested)
        {
            lock (_sync)
                if (review.Status == "PREPARING") review.Status = "CANCELED";
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            HostLog.Warn($"PULL 预检失败（{ex.GetType().Name}）");
            lock (_sync)
            {
                if (review.Status == "PREPARING")
                {
                    review.Status = "FAILED";
                    review.Message = "PULL 预检失败，请检查日志后重新预检";
                }
            }
        }
    }

    private bool TryFind(string? id, out Review review, out CommandResult? error)
    {
        if (string.IsNullOrWhiteSpace(id) || !_reviews.TryGetValue(id.Trim(), out review!))
        {
            review = null!;
            error = CommandResult.Failure(BridgeErrorCodes.NotFound, "PULL 预检不存在或已失效，请重新预检");
            return false;
        }
        error = null;
        return true;
    }

    private static string Key(string componentId, string repoType) => componentId + "\0" + repoType;

    private sealed class Review
    {
        public Review(string id, (string Component, string Type)[] targets, CancellationTokenSource cancellation)
        {
            Id = id;
            Targets = targets;
            Cancellation = cancellation;
        }

        public string Id { get; }
        public (string Component, string Type)[] Targets { get; }
        public CancellationTokenSource Cancellation { get; }
        public Task Work { get; set; } = Task.CompletedTask;
        public string Status { get; set; } = "PREPARING";
        public int Completed { get; set; }
        public string? Message { get; set; }
        public List<PullPreflightItem> Items { get; } = new();
        public Dictionary<string, string> Choices { get; } = new(StringComparer.OrdinalIgnoreCase);
    }
}
