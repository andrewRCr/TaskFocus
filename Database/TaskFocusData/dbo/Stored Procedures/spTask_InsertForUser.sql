CREATE PROCEDURE [dbo].[spTask_InsertForUser]
	@Id int = NULL,
	@UserId nvarchar(128),
	@TaskName nvarchar(max),
	@Completed bit = 0,
	@DateCompleted datetime2 = NULL,
	@ContextId int = NULL,
	@ContextName nvarchar(128) = NULL,
	@ProjectId int = NULL,
	@ProjectName nvarchar(128) = NULL,
	@DueDate datetime2 = NULL,
	@InboxIndex int = NULL,
	@ProjectIndex int = NULL,
	@ContextIndex int = NULL,
	@Starred bit = 0,
	@TodayIndex int = NULL,
	@CleanedUp bit = 0,
	@ClientLastUpdated datetimeoffset(7),
	@ServerLastUpdated datetimeoffset(7),
	@CreateKey UNIQUEIDENTIFIER = NULL
AS
BEGIN
	SET NOCOUNT ON;

	IF @CreateKey IS NOT NULL
	BEGIN
		SET XACT_ABORT ON;
		BEGIN TRANSACTION;
		DECLARE @Hit int;
		SELECT @Hit = Id FROM dbo.Task WITH (UPDLOCK, HOLDLOCK) WHERE UserId = @UserId AND CreateKey = @CreateKey;
		IF @Hit IS NOT NULL
		BEGIN
			SELECT * FROM dbo.Task WHERE Id = @Hit;
			COMMIT TRANSACTION;
			RETURN;
		END
	END

	INSERT INTO dbo.Task(UserId, TaskName, Completed, DateCompleted, ContextId, ProjectId, DueDate, InboxIndex, ProjectIndex, ContextIndex, Starred, TodayIndex, CleanedUp, ClientLastUpdated, ServerLastUpdated, CreateKey)
	OUTPUT inserted.*
	SELECT @UserId, @TaskName, cast(@Completed as bit), @DateCompleted, @ContextId, @ProjectId, @DueDate, @InboxIndex, @ProjectIndex, @ContextIndex, @Starred, @TodayIndex, @CleanedUp, @ClientLastUpdated, @ServerLastUpdated, @CreateKey
	WHERE (@ProjectId IS NULL OR EXISTS (
			SELECT 1 FROM dbo.Project WITH (HOLDLOCK) WHERE Id = @ProjectId AND UserId = @UserId
		))
		AND (@ContextId IS NULL OR EXISTS (
			SELECT 1 FROM dbo.Context WITH (HOLDLOCK) WHERE Id = @ContextId AND UserId = @UserId
		));

	IF @CreateKey IS NOT NULL COMMIT TRANSACTION;
END
