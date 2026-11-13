using LauncherLess.Desktop.Models.Epic;
using LauncherLess.Desktop.Services.Offers;
using Microsoft.Data.Sqlite;
using System.Net.Http;
using System.Text.Json;

namespace LauncherLess.Desktop.Services;

public enum SyncFailureCategory
{
    Authentication,
    Permission,
    RateLimited,
    Offline,
    Timeout,
    Protocol,
    Storage,
    Service,
    Cancelled
}

public static class SyncFailureClassifier
{
    public static SyncFailureCategory Classify(Exception error) => error switch
    {
        ProviderConnectionRequiredException => SyncFailureCategory.Authentication,
        Achievements.AchievementProviderException { Kind: Models.Achievements.AchievementSyncFailureKind.Authentication } => SyncFailureCategory.Authentication,
        Achievements.AchievementProviderException { Kind: Models.Achievements.AchievementSyncFailureKind.Permission } => SyncFailureCategory.Permission,
        Achievements.AchievementProviderException { Kind: Models.Achievements.AchievementSyncFailureKind.RateLimited } => SyncFailureCategory.RateLimited,
        Achievements.AchievementProviderException { Kind: Models.Achievements.AchievementSyncFailureKind.Network or Models.Achievements.AchievementSyncFailureKind.ServiceUnavailable } => SyncFailureCategory.Service,
        Achievements.AchievementProviderException { Kind: Models.Achievements.AchievementSyncFailureKind.Storage } => SyncFailureCategory.Storage,
        AccountLibraries.AccountLibraryException { Code: "Http401" or "Http403" } => SyncFailureCategory.Authentication,
        AccountLibraries.AccountLibraryException { Code: "Http429" } => SyncFailureCategory.RateLimited,
        EpicApiException { Failure: EpicFailure.Authentication } => SyncFailureCategory.Authentication,
        EpicApiException { Failure: EpicFailure.Permission } => SyncFailureCategory.Permission,
        EpicApiException { Failure: EpicFailure.RateLimited } => SyncFailureCategory.RateLimited,
        EpicApiException { Failure: EpicFailure.Protocol } => SyncFailureCategory.Protocol,
        EpicApiException { Failure: EpicFailure.Storage } => SyncFailureCategory.Storage,
        EpicApiException { Failure: EpicFailure.Service } => SyncFailureCategory.Service,
        OfferApiException { Failure: OfferApiFailure.Authentication } => SyncFailureCategory.Authentication,
        OfferApiException { Failure: OfferApiFailure.Permission } => SyncFailureCategory.Permission,
        OfferApiException { Failure: OfferApiFailure.RateLimited } => SyncFailureCategory.RateLimited,
        OfferApiException { Failure: OfferApiFailure.Protocol } => SyncFailureCategory.Protocol,
        OfferApiException => SyncFailureCategory.Service,
        OperationCanceledException => SyncFailureCategory.Timeout,
        TimeoutException => SyncFailureCategory.Timeout,
        HttpRequestException { StatusCode: System.Net.HttpStatusCode.TooManyRequests } => SyncFailureCategory.RateLimited,
        HttpRequestException { StatusCode: System.Net.HttpStatusCode.Unauthorized } => SyncFailureCategory.Authentication,
        HttpRequestException { StatusCode: System.Net.HttpStatusCode.Forbidden } => SyncFailureCategory.Permission,
        HttpRequestException => SyncFailureCategory.Service,
        UnauthorizedAccessException => SyncFailureCategory.Permission,
        SqliteException => SyncFailureCategory.Storage,
        IOException => SyncFailureCategory.Storage,
        InvalidDataException or JsonException or FormatException => SyncFailureCategory.Protocol,
        _ => SyncFailureCategory.Protocol
    };
}
