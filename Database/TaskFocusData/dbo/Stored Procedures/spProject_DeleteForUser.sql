CREATE PROCEDURE [dbo].[spProject_DeleteForUser]
	@Id int,
	@UserId nvarchar(128)
AS
BEGIN
	SET NOCOUNT ON;
	SET XACT_ABORT ON;

	DECLARE @Now datetimeoffset = SYSDATETIMEOFFSET();

	BEGIN TRANSACTION;

	-- its tasks stay, without it. one that isn't in the Inbox goes to the end of it, in the order they had here
	DECLARE @LastInboxIndex int = (SELECT ISNULL(MAX(InboxIndex), -1) FROM dbo.Task WHERE UserId = @UserId);

	WITH NotInInbox AS (
		SELECT InboxIndex, ROW_NUMBER() OVER (ORDER BY ProjectIndex, Id) AS Place
		FROM dbo.Task
		WHERE ProjectId = @Id AND UserId = @UserId AND InboxIndex IS NULL AND CleanedUp = 0
	)
	UPDATE NotInInbox SET InboxIndex = @LastInboxIndex + Place;

	-- both stamps move on, also past one from a device whose clock is ahead. released desktops fetch by the server's,
	-- and by the client's they know that an edit still naming this project is out of date
	UPDATE dbo.Task
	SET ProjectId = NULL, ProjectIndex = NULL, ClientLastUpdated = Stamp, ServerLastUpdated = Stamp
	FROM dbo.Task
	CROSS APPLY (SELECT CASE WHEN ServerLastUpdated < @Now THEN @Now ELSE DATEADD(millisecond, 1, ServerLastUpdated) END AS Stamp) AS Moved
	WHERE ProjectId = @Id AND UserId = @UserId;

	-- a task filed under it since then makes the foreign key refuse: all of this is undone, and the app sends it again
	DELETE FROM dbo.Project
	WHERE Id = @Id AND UserId = @UserId;

	DECLARE @Deleted int = @@ROWCOUNT;
	COMMIT TRANSACTION;

	SELECT @Deleted;
END
