CREATE PROCEDURE [dbo].[spUser_DeleteDemo]
    @Id NVARCHAR(128)
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    BEGIN TRANSACTION;
    DELETE dbo.Task WHERE UserId = @Id;
    DELETE dbo.Project WHERE UserId = @Id;
    DELETE dbo.Context WHERE UserId = @Id;
    DELETE dbo.UserSettings WHERE Id = @Id;
    DELETE dbo.[User] WHERE Id = @Id;
    COMMIT;
END
