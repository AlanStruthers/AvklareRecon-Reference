-- Additive correction. Migration 016 and its applied receipts remain immutable.
REVOKE DELETE ON [identity].AspNetUsers FROM AvklareIdentityRuntime;
REVOKE UPDATE ON [identity].AspNetUserRoles FROM AvklareIdentityRuntime;
REVOKE DELETE ON [identity].AspNetUserTokens FROM AvklareIdentityRuntime;
REVOKE SELECT ON SCHEMA::[identity] FROM AvklareIdentityRuntime;
GRANT SELECT ON [identity].AspNetUsers TO AvklareIdentityRuntime;
GRANT SELECT ON [identity].AspNetRoles TO AvklareIdentityRuntime;
GRANT SELECT ON [identity].AspNetUserRoles TO AvklareIdentityRuntime;
GRANT SELECT ON [identity].AspNetUserTokens TO AvklareIdentityRuntime;
GRANT SELECT ON [identity].AspNetUserClaims TO AvklareIdentityRuntime;
GRANT SELECT ON [identity].AspNetRoleClaims TO AvklareIdentityRuntime;
