CREATE PROCEDURE [dbo].[spUser_EnsureProfile]
    @Id NVARCHAR(128),
    @FirstName NVARCHAR(50),
    @LastName NVARCHAR(50),
    @Email NVARCHAR(256)
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    BEGIN TRY
        BEGIN TRANSACTION;

        IF NOT EXISTS (SELECT 1 FROM dbo.[User] WITH (UPDLOCK, HOLDLOCK) WHERE Id = @Id)
            INSERT dbo.[User] (Id, FirstName, LastName, Email) VALUES (@Id, @FirstName, @LastName, @Email);

        IF NOT EXISTS (SELECT 1 FROM dbo.UserSettings WITH (UPDLOCK, HOLDLOCK) WHERE Id = CONVERT(NCHAR(128), @Id))
            INSERT dbo.UserSettings (Id) VALUES (@Id);

        COMMIT;
    END TRY
    BEGIN CATCH
        IF XACT_STATE() <> 0 ROLLBACK;
        THROW;
    END CATCH
END
