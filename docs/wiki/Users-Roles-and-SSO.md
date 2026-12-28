# Users, Roles and SSO

Every person signs in with their own account. An account sees nothing until it gets a role: Viewer or
Manager on a product or a folder, or administrator of the whole server. People can sign in with a
password, or through your identity provider (single sign-on).

## Roles

| Role | Where it is given | What it allows |
|---|---|---|
| Viewer | a product or a folder | See the sensors, their history and alerts |
| Manager | a product | Also change the product, its sensors, alerts, access keys and members |
| Manager | a folder | Also change the folder: its settings, chats, members |
| Administrator | the user | Everything on the server: users, all products, settings, chats, schedules, updates |

On the [dashboards](Dashboards) a Viewer and a Manager see the sensors of their own products, and only
an administrator creates and changes dashboards.

A product or a sensor you have no role for is not shown, and its address answers as if it did not
exist. A role on a product covers everything below it; there are no roles on single nodes or
sensors.

## Create a user

1. **Configuration → Users → Add member** (administrator).
2. Enter **Username** and **Password** (8 characters or more). Tick **Admin** only for people who run
   the server.
3. Give the user roles, as below. Without a role, the user sees an empty tree.

## Give a role

- **On a product:** open the product's settings (**Products**, the product, **Edit**), section
  **Members**: choose the user and `ProductManager` or `ProductViewer`.
- **On a folder:** open the folder's settings, tab **Users**. Use it when a team works with all
  products of the folder.

A Manager of the product or folder can do this too; it does not need an administrator.

## People can register themselves

While single sign-on is off, anyone who can open the web UI can create an account at
`/Account/Registration`. Such an account has no roles: it sees no products and no dashboards. Still:

- keep the web UI inside your network, or turn on single sign-on, which switches registration off;
- look through **Configuration → Users** from time to time and delete accounts you do not know, above all
  before you turn on single sign-on.

## Remove access

Delete the user, or remove the role. Both act at once, and the user's API tokens lose the same rights
at the same moment. To stop only the tokens, choose **Revoke API tokens** on the user's row.

## Single sign-on

HSM signs people in through any OpenID Connect provider, such as Authentik or Keycloak. It is off by
default, and password sign-in keeps working next to it.

1. **At the provider**, create a confidential client for HSM:
   - redirect URI: `https://<HSM_DOMAIN>/signin-oidc`, exactly the address people open;
   - scopes `openid` and `profile`;
   - the claim `preferred_username` with the user name, and `groups` if a group decides who is an
     administrator;
   - allow only the people who may use HSM: HSM itself has no such filter.
2. **Put the client secret** into `.env`, never into the settings file:

   ```ini
   HSM_OIDC_CLIENT_SECRET=<client secret>
   ```

3. **Stop the server and fill in** the section `Oidc` of `Config/appsettings.json`:

   ```json
   "Oidc": {
     "Enabled": true,
     "Authority": "https://<your provider's issuer address>",
     "ClientId": "<client id>",
     "AdminGroup": "hsm-admins",
     "DisplayName": "Company account"
   }
   ```

   Every key is described in [Server Settings](Reference-Server-Settings#oidc).
4. **Start it again:** `docker compose up -d`.

Check: the sign-in page shows **Sign in with Company account**, and it lets you in.

### What to know about it

- **The user name decides.** A person signs in to the HSM user with the same name, also when that user
  was created with a password. So people must not be able to change their own user name at the
  provider.
- **A new person** gets an HSM user on the first sign-in, without roles. Set `AutoCreateUsers` to
  `false` to accept only existing users.
- **`AdminGroup`** makes its members administrators and takes it away from those who left the group, at
  each sign-in. A user who also has a password does not become an administrator this way.
- **The user `default`** can never sign in through the provider.
- **To remove a person, remove them at the provider.** A user deleted only in HSM is created again at
  the next sign-in.

### If it fails

| Symptom | What to do |
|---|---|
| No SSO button | The section is incomplete or wrong. `Logs/HSM-error-log.txt` lists every problem in one line. |
| "Provider unavailable" | HSM cannot reach `<Authority>/.well-known/openid-configuration`. |
| The person signs in and sees nothing | They have no role yet. |

## See also

- [Security Checklist](Security-Checklist)
- [API Tokens](API-Tokens)
