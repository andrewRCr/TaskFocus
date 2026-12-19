CREATE TABLE [dbo].[Context]
(
	[Id] INT NOT NULL PRIMARY KEY IDENTITY, 
    [UserId] NVARCHAR(128) NOT NULL, 
    [ContextName] NVARCHAR(50) NOT NULL, 
    [OrderIndex] INT NULL, 
    [ClientLastUpdated] DATETIMEOFFSET NOT NULL DEFAULT getutcdate(), 
    [ServerLastUpdated] DATETIMEOFFSET NOT NULL DEFAULT getutcdate(), 
    [CreateKey] UNIQUEIDENTIFIER NULL,
    CONSTRAINT [FK_Context_ToUser] FOREIGN KEY (UserId) REFERENCES [User](Id)
)
GO

CREATE UNIQUE INDEX [UX_Context_UserId_CreateKey]
    ON [dbo].[Context] ([UserId], [CreateKey]) WHERE [CreateKey] IS NOT NULL;
