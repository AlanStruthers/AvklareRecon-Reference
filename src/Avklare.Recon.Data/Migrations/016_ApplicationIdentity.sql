IF SCHEMA_ID(N'identity') IS NULL EXEC(N'CREATE SCHEMA [identity];');
GO


CREATE TABLE [identity].[AspNetRoles] (
    [Id] nvarchar(64) NOT NULL,
    [Name] nvarchar(256) NULL,
    [NormalizedName] nvarchar(256) NULL,
    [ConcurrencyStamp] nvarchar(max) NULL,
    CONSTRAINT [PK_AspNetRoles] PRIMARY KEY ([Id])
);
GO


CREATE TABLE [identity].[AspNetUsers] (
    [Id] nvarchar(64) NOT NULL,
    [IsActive] bit NOT NULL,
    [DisplayName] nvarchar(120) NOT NULL,
    [UserName] nvarchar(256) NULL,
    [NormalizedUserName] nvarchar(256) NULL,
    [Email] nvarchar(256) NULL,
    [NormalizedEmail] nvarchar(256) NULL,
    [EmailConfirmed] bit NOT NULL,
    [PasswordHash] nvarchar(max) NULL,
    [SecurityStamp] nvarchar(max) NULL,
    [ConcurrencyStamp] nvarchar(max) NULL,
    [PhoneNumber] nvarchar(max) NULL,
    [PhoneNumberConfirmed] bit NOT NULL,
    [TwoFactorEnabled] bit NOT NULL,
    [LockoutEnd] datetimeoffset NULL,
    [LockoutEnabled] bit NOT NULL,
    [AccessFailedCount] int NOT NULL,
    CONSTRAINT [PK_AspNetUsers] PRIMARY KEY ([Id])
);
GO


CREATE TABLE [identity].[AspNetRoleClaims] (
    [Id] int NOT NULL IDENTITY,
    [RoleId] nvarchar(64) NOT NULL,
    [ClaimType] nvarchar(max) NULL,
    [ClaimValue] nvarchar(max) NULL,
    CONSTRAINT [PK_AspNetRoleClaims] PRIMARY KEY ([Id]),
    CONSTRAINT [FK_AspNetRoleClaims_AspNetRoles_RoleId] FOREIGN KEY ([RoleId]) REFERENCES [identity].[AspNetRoles] ([Id]) ON DELETE CASCADE
);
GO


CREATE TABLE [identity].[AspNetUserClaims] (
    [Id] int NOT NULL IDENTITY,
    [UserId] nvarchar(64) NOT NULL,
    [ClaimType] nvarchar(max) NULL,
    [ClaimValue] nvarchar(max) NULL,
    CONSTRAINT [PK_AspNetUserClaims] PRIMARY KEY ([Id]),
    CONSTRAINT [FK_AspNetUserClaims_AspNetUsers_UserId] FOREIGN KEY ([UserId]) REFERENCES [identity].[AspNetUsers] ([Id]) ON DELETE CASCADE
);
GO


CREATE TABLE [identity].[AspNetUserLogins] (
    [LoginProvider] nvarchar(128) NOT NULL,
    [ProviderKey] nvarchar(128) NOT NULL,
    [ProviderDisplayName] nvarchar(max) NULL,
    [UserId] nvarchar(64) NOT NULL,
    CONSTRAINT [PK_AspNetUserLogins] PRIMARY KEY ([LoginProvider], [ProviderKey]),
    CONSTRAINT [FK_AspNetUserLogins_AspNetUsers_UserId] FOREIGN KEY ([UserId]) REFERENCES [identity].[AspNetUsers] ([Id]) ON DELETE CASCADE
);
GO


CREATE TABLE [identity].[AspNetUserRoles] (
    [UserId] nvarchar(64) NOT NULL,
    [RoleId] nvarchar(64) NOT NULL,
    CONSTRAINT [PK_AspNetUserRoles] PRIMARY KEY ([UserId], [RoleId]),
    CONSTRAINT [FK_AspNetUserRoles_AspNetRoles_RoleId] FOREIGN KEY ([RoleId]) REFERENCES [identity].[AspNetRoles] ([Id]) ON DELETE CASCADE,
    CONSTRAINT [FK_AspNetUserRoles_AspNetUsers_UserId] FOREIGN KEY ([UserId]) REFERENCES [identity].[AspNetUsers] ([Id]) ON DELETE CASCADE
);
GO


CREATE TABLE [identity].[AspNetUserTokens] (
    [UserId] nvarchar(64) NOT NULL,
    [LoginProvider] nvarchar(128) NOT NULL,
    [Name] nvarchar(128) NOT NULL,
    [Value] nvarchar(max) NULL,
    CONSTRAINT [PK_AspNetUserTokens] PRIMARY KEY ([UserId], [LoginProvider], [Name]),
    CONSTRAINT [FK_AspNetUserTokens_AspNetUsers_UserId] FOREIGN KEY ([UserId]) REFERENCES [identity].[AspNetUsers] ([Id]) ON DELETE CASCADE
);
GO


CREATE INDEX [IX_AspNetRoleClaims_RoleId] ON [identity].[AspNetRoleClaims] ([RoleId]);
GO


CREATE UNIQUE INDEX [RoleNameIndex] ON [identity].[AspNetRoles] ([NormalizedName]) WHERE [NormalizedName] IS NOT NULL;
GO


CREATE INDEX [IX_AspNetUserClaims_UserId] ON [identity].[AspNetUserClaims] ([UserId]);
GO


CREATE INDEX [IX_AspNetUserLogins_UserId] ON [identity].[AspNetUserLogins] ([UserId]);
GO


CREATE INDEX [IX_AspNetUserRoles_RoleId] ON [identity].[AspNetUserRoles] ([RoleId]);
GO


CREATE UNIQUE INDEX [IX_AspNetUserRoles_UserId] ON [identity].[AspNetUserRoles] ([UserId]);
GO


CREATE UNIQUE INDEX [EmailIndex] ON [identity].[AspNetUsers] ([NormalizedEmail]) WHERE [NormalizedEmail] IS NOT NULL;
GO


CREATE UNIQUE INDEX [UserNameIndex] ON [identity].[AspNetUsers] ([NormalizedUserName]) WHERE [NormalizedUserName] IS NOT NULL;
GO


CREATE TABLE [identity].[SecurityEvent] (
    EventId bigint IDENTITY PRIMARY KEY,
    ActorUserId nvarchar(450) NOT NULL,
    SubjectUserId nvarchar(450) NOT NULL,
    Action varchar(40) NOT NULL,
    OccurredAtUtc datetime2 NOT NULL DEFAULT SYSUTCDATETIME()
);
CREATE UNIQUE INDEX OneBootstrap ON [identity].[SecurityEvent](Action) WHERE Action='Bootstrap';
GO
CREATE PROCEDURE [identity].AppendSecurityEvent
    @ActorUserId nvarchar(450),@SubjectUserId nvarchar(450),@Action varchar(40)
AS
BEGIN
    SET NOCOUNT ON;
    IF @ActorUserId IS NULL OR @SubjectUserId IS NULL OR @Action NOT IN
      ('Bootstrap','Created','Activated','Recovered','Disabled','RoleChanged','Revoked','PasswordChanged','ProfileChanged','MfaEnabled','MfaReset','RecoveryCodes','Registered')
        THROW 51703,'Invalid security event.',1;
    INSERT [identity].SecurityEvent(ActorUserId,SubjectUserId,Action) VALUES(@ActorUserId,@SubjectUserId,@Action);
END;
GO
CREATE PROCEDURE [identity].LockAdministration
AS
BEGIN
    SET NOCOUNT ON;
    IF @@TRANCOUNT=0 THROW 51704,'Administration requires a transaction.',1;
    DECLARE @result int;
    EXEC @result=sys.sp_getapplock @Resource='AvklareIdentityAdministration',@LockMode='Exclusive',@LockOwner='Transaction',@LockTimeout=10000;
    IF @result<0 THROW 51705,'Cannot serialize account administration.',1;
END;
GO
CREATE ROLE AvklareIdentityRuntime;
GRANT SELECT ON SCHEMA::[identity] TO AvklareIdentityRuntime;
GRANT VIEW DEFINITION ON SCHEMA::[identity] TO AvklareIdentityRuntime;
GRANT INSERT,UPDATE,DELETE ON [identity].AspNetUsers TO AvklareIdentityRuntime;
GRANT INSERT,UPDATE,DELETE ON [identity].AspNetUserRoles TO AvklareIdentityRuntime;
GRANT INSERT,UPDATE,DELETE ON [identity].AspNetUserTokens TO AvklareIdentityRuntime;
GRANT EXECUTE ON [identity].AppendSecurityEvent TO AvklareIdentityRuntime;
GRANT EXECUTE ON [identity].LockAdministration TO AvklareIdentityRuntime;
INSERT [identity].AspNetRoles(Id,Name,NormalizedName,ConcurrencyStamp)
VALUES(N'Administrator',N'Administrator',N'ADMINISTRATOR',N'fixed-v1'),
      (N'Accountant',N'Accountant',N'ACCOUNTANT',N'fixed-v1'),
      (N'Viewer',N'Viewer',N'VIEWER',N'fixed-v1');
GO


