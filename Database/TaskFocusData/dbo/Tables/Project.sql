CREATE TABLE [dbo].[Project]
(
	[Id] INT NOT NULL PRIMARY KEY IDENTITY, 
    [UserId] NVARCHAR(128) NOT NULL, 
    [ProjectName] NVARCHAR(128) NOT NULL,
    [ContextId] INT NULL, 
    [DueDate] DATETIME2 NULL, 
    [Completed] BIT NOT NULL DEFAULT 0, 
    [DateCompleted] DATETIME2 NULL, 
    [OrderIndex] INT NULL, 
    [ClientLastUpdated] DATETIMEOFFSET NOT NULL DEFAULT getutcdate(), 
    [ServerLastUpdated] DATETIMEOFFSET NOT NULL DEFAULT getutcdate(), 
    [CreateKey] UNIQUEIDENTIFIER NULL,
    CONSTRAINT [FK_Project_ToUser] FOREIGN KEY (UserId) REFERENCES [User](Id), 
    CONSTRAINT [FK_Project_ToContext] FOREIGN KEY (ContextId) REFERENCES Context(Id)
)
GO

CREATE UNIQUE INDEX [UX_Project_UserId_CreateKey]
    ON [dbo].[Project] ([UserId], [CreateKey]) WHERE [CreateKey] IS NOT NULL;
