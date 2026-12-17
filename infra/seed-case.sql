-- Creates one Active case on the shared platform number, with its two parties and their user
-- accounts. Until the portal (Phase B/C) can create cases, this is how a case is set up.
-- Fill in the four values below (E.164, +1XXXXXXXXXX), then run it (docs/deploy.md, step 5).
-- Existing users (matched by phone) are reused; the case gets a free 4-digit ShortId.
-- Prints the new case id and ShortId. Never commit real phone numbers.

DECLARE @InviterName  nvarchar(100) = N'Parent A';
DECLARE @InviterPhone nvarchar(20)  = N'+1XXXXXXXXXX';
DECLARE @InviteeName  nvarchar(100) = N'Parent B';
DECLARE @InviteePhone nvarchar(20)  = N'+1XXXXXXXXXX';

-- The shared platform number (Twilio__PlatformNumber in infra/main.bicep). Every case uses it.
DECLARE @PlatformNumber nvarchar(20) = N'+12075315825';

SET XACT_ABORT ON;

IF @InviterPhone LIKE N'%X%' OR @InviteePhone LIKE N'%X%'
   OR @InviterPhone NOT LIKE N'+[0-9]%' OR @InviteePhone NOT LIKE N'+[0-9]%'
BEGIN
    THROW 50001, 'Fill in both phone numbers in E.164 form (+1XXXXXXXXXX placeholders remain).', 1;
END;
IF @InviterPhone = @InviteePhone
BEGIN
    THROW 50002, 'The two parents must have different phone numbers.', 1;
END;

BEGIN TRANSACTION;

DECLARE @InviterUserId uniqueidentifier = (SELECT Id FROM Users WHERE PhoneE164 = @InviterPhone);
IF @InviterUserId IS NULL
BEGIN
    SET @InviterUserId = NEWID();
    INSERT INTO Users (Id, PhoneE164, DisplayName, CreatedAt)
    VALUES (@InviterUserId, @InviterPhone, @InviterName, SYSDATETIMEOFFSET());
END;

DECLARE @InviteeUserId uniqueidentifier = (SELECT Id FROM Users WHERE PhoneE164 = @InviteePhone);
IF @InviteeUserId IS NULL
BEGIN
    SET @InviteeUserId = NEWID();
    INSERT INTO Users (Id, PhoneE164, DisplayName, CreatedAt)
    VALUES (@InviteeUserId, @InviteePhone, @InviteeName, SYSDATETIMEOFFSET());
END;

-- A random 4-digit ShortId not used by any non-Closed case (the unique index ignores Closed ones).
DECLARE @ShortId nvarchar(4);
DECLARE @Tries int = 0;
WHILE @ShortId IS NULL
BEGIN
    SET @ShortId = RIGHT(N'0000' + CAST(ABS(CHECKSUM(NEWID())) % 10000 AS nvarchar(4)), 4);
    IF EXISTS (SELECT 1 FROM Cases WHERE ShortId = @ShortId AND Status <> N'Closed')
    BEGIN
        SET @ShortId = NULL;
        SET @Tries += 1;
        IF @Tries > 1000 THROW 50003, 'No free 4-digit ShortId found.', 1;
    END;
END;

DECLARE @CaseId uniqueidentifier = NEWID();

INSERT INTO Cases (Id, Status, ShortId, CreatedByUserId, CreatedAt)
VALUES (@CaseId, N'Active', @ShortId, @InviterUserId, SYSDATETIMEOFFSET());

INSERT INTO CaseNumbers (Id, CaseId, TwilioNumberE164, MessagingServiceSid)
VALUES (NEWID(), @CaseId, @PlatformNumber, N'');

INSERT INTO Parties (Id, CaseId, DisplayName, PhoneE164, Role, UserId)
VALUES (NEWID(), @CaseId, @InviterName, @InviterPhone, N'Inviter', @InviterUserId),
       (NEWID(), @CaseId, @InviteeName, @InviteePhone, N'Invitee', @InviteeUserId);

COMMIT;

SELECT @CaseId AS CaseId, @ShortId AS ShortId;
