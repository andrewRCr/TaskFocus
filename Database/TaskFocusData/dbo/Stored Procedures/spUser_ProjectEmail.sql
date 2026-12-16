CREATE PROCEDURE [dbo].[spUser_ProjectEmail]
    @Id NVARCHAR(450),
    @Email NVARCHAR(256),
    @Revision BIGINT
AS
BEGIN
    SET NOCOUNT ON;

    UPDATE dbo.[User]
    SET Email = @Email, EmailRevision = @Revision
    WHERE Id = @Id AND EmailRevision < @Revision;

    SELECT CONVERT(bit, CASE WHEN EXISTS (
        SELECT 1 FROM dbo.[User] WHERE Id = @Id AND EmailRevision >= @Revision
    ) THEN 1 ELSE 0 END);
END
