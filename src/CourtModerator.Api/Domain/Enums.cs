namespace CourtModerator.Api.Domain;

public enum CaseStatus
{
    Active,
    Closed,
    Pending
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
    /// <summary>Handed to the carrier. CarrierStatus confirms it once the carrier reports back.</summary>
    Delivered,
    Blocked,
    Held,
    PendingRephrase,
    /// <summary>Relayed, but the carrier reported it undelivered or failed (see CarrierErrorCode).</summary>
    Undelivered,
    /// <summary>Not relayed: answered from the case record and the asker was texted the answer.</summary>
    AutoAnswered
}
