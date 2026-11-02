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
        HttpRequestException => SyncFailureCategory.Service,
        UnauthorizedAccessException => SyncFailureCategory.Permission,
        SqliteException => SyncFailureCategory.Storage,
        IOException => SyncFailureCategory.Storage,
        InvalidDataException or JsonException or FormatException => SyncFailureCategory.Protocol,
        _ => SyncFailureCategory.Protocol
    };
}
