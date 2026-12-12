USE [TicketToRideVietNam];
GO
IF OBJECT_ID(N'dbo.Friendships', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.Friendships (
        RequesterId    uniqueidentifier NOT NULL,
        AddresseeId    uniqueidentifier NOT NULL,
        Status         nvarchar(10)     NOT NULL CONSTRAINT DF_Friendships_Status DEFAULT N'Pending',
        CreatedAtUtc   datetime2(0)     NOT NULL CONSTRAINT DF_Friendships_Created DEFAULT SYSUTCDATETIME(),
        RespondedAtUtc datetime2(0)     NULL,
        CONSTRAINT PK_Friendships PRIMARY KEY (RequesterId, AddresseeId),
        CONSTRAINT FK_Friendships_Requester FOREIGN KEY (RequesterId) REFERENCES dbo.Accounts(AccountId),
        CONSTRAINT FK_Friendships_Addressee FOREIGN KEY (AddresseeId) REFERENCES dbo.Accounts(AccountId),
        CONSTRAINT CK_Friendships_NotSelf CHECK (RequesterId <> AddresseeId),
        CONSTRAINT CK_Friendships_Status CHECK (Status IN (N'Pending', N'Accepted'))
    );
    CREATE INDEX IX_Friendships_Addressee ON dbo.Friendships (AddresseeId);
END
GO
SELECT * FROM dbo.Friendships;