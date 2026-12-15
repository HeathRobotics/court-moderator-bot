namespace CourtModerator.Api.Inbound;

/// <summary>Represents a relay work item to be processed asynchronously.</summary>
public record RelayJob(Guid MessageId, string? RephraseReply = null);
