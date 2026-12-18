CREATE PROCEDURE [dbo].[spContext_Insert]
	@Id int = NULL,
	@UserId nvarchar(128),
	@ContextName nvarchar(128) = NULL,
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
		SELECT @Hit = Id FROM dbo.Context WITH (UPDLOCK, HOLDLOCK) WHERE UserId = @UserId AND CreateKey = @CreateKey;
		IF @Hit IS NOT NULL
		BEGIN
			SELECT * FROM dbo.Context WHERE Id = @Hit;
			COMMIT TRANSACTION;
			RETURN;
		END
	END

	INSERT INTO dbo.Context(UserId, ContextName, OrderIndex, ClientLastUpdated, ServerLastUpdated, CreateKey)
	OUTPUT inserted.*
	VALUES(@UserId, @ContextName, @OrderIndex, @ClientLastUpdated, @ServerLastUpdated, @CreateKey);

	IF @CreateKey IS NOT NULL COMMIT TRANSACTION;
END