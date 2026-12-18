CREATE PROCEDURE [dbo].[spProject_InsertForUser]
	@Id int = NULL,
	@UserId nvarchar(128),
	@ProjectName nvarchar(max),
	@ContextId int = NULL,
	@ContextName nvarchar(128) = NULL,
	@DueDate datetime2 = NULL,
	@Completed bit = 0,
	@DateCompleted datetime2 = NULL,
	@OrderIndex int = NULL,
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
		SELECT @Hit = Id FROM dbo.Project WITH (UPDLOCK, HOLDLOCK) WHERE UserId = @UserId AND CreateKey = @CreateKey;
		IF @Hit IS NOT NULL
		BEGIN
			SELECT * FROM dbo.Project WHERE Id = @Hit;
			COMMIT TRANSACTION;
			RETURN;
		END
	END

	INSERT INTO dbo.Project(UserId, ProjectName, ContextId, DueDate, Completed, DateCompleted, OrderIndex, ClientLastUpdated, ServerLastUpdated, CreateKey)
	OUTPUT inserted.*
	SELECT @UserId, @ProjectName, @ContextId, @DueDate, cast(@Completed as bit), @DateCompleted, @OrderIndex, @ClientLastUpdated, @ServerLastUpdated, @CreateKey
	WHERE (@ContextId IS NULL OR EXISTS (
			SELECT 1 FROM dbo.Context WITH (HOLDLOCK) WHERE Id = @ContextId AND UserId = @UserId
		));

	IF @CreateKey IS NOT NULL COMMIT TRANSACTION;
END
