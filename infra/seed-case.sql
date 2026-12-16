-- Creates one case with its Twilio number and two parties. Until Plan 2 (sign-up and provisioning)
-- this is how a case is set up. Fill in the five values below, then run it (docs/deploy.md, step 5).
-- All phone numbers in E.164 (+1XXXXXXXXXX).

DECLARE @TwilioNumber        nvarchar(20)  = N'+1XXXXXXXXXX';  -- the case number you bought in Twilio
DECLARE @MessagingServiceSid nvarchar(64)  = N'MGxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx'; -- Twilio Messaging Service (A2P campaign)
DECLARE @InviterName         nvarchar(100) = N'Parent A';
DECLARE @InviterPhone        nvarchar(20)  = N'+1XXXXXXXXXX';
DECLARE @InviteeName         nvarchar(100) = N'Parent B';
DECLARE @InviteePhone        nvarchar(20)  = N'+1XXXXXXXXXX';

SET XACT_ABORT ON;
BEGIN TRANSACTION;

DECLARE @CaseId uniqueidentifier = NEWID();

INSERT INTO Cases (Id, Status, CreatedAt)
VALUES (@CaseId, N'Active', SYSDATETIMEOFFSET());

INSERT INTO CaseNumbers (Id, CaseId, TwilioNumberE164, MessagingServiceSid)
VALUES (NEWID(), @CaseId, @TwilioNumber, @MessagingServiceSid);

INSERT INTO Parties (Id, CaseId, DisplayName, PhoneE164, Role)
VALUES (NEWID(), @CaseId, @InviterName, @InviterPhone, N'Inviter'),
       (NEWID(), @CaseId, @InviteeName, @InviteePhone, N'Invitee');

COMMIT;

SELECT @CaseId AS CaseId;
