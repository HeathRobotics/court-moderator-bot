namespace CourtModerator.Api.Domain;

public enum CaseStatus
{
    Active,
    Closed
}

public enum PartyRole
{
    Inviter,
    Invitee
}

public enum MessageTier
{
    Clean,
    Heated,
    Abusive,
    /// <summary>Legacy: topic no longer decides delivery. Kept so earlier rulings still load.</summary>
    OffTopic,
    Crisis
}

public enum Authorship
{
    User,
    Ai
}

public enum DeliveryState
{
    /// <summary>Persisted by the webhook; not yet moderated. Re-enqueued on worker startup.</summary>
    Received,
    Delivered,
    Blocked,
    Held,
    PendingRephrase
}
