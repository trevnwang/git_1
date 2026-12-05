namespace MbdGitTool.Core.Contracts;

public sealed record NotificationDto(
    long Id, string Type, string Level, string Title, string Detail, string At, bool Read);

public sealed record NotificationPageDto(IReadOnlyList<NotificationDto> Items, int Total, int Unread);

public sealed record GetNotificationsParams(int Limit = 100, int Offset = 0);

public sealed record MarkNotificationReadParams(long? Id = null);
