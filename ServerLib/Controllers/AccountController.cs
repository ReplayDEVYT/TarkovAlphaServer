using Newtonsoft.Json;
using ServerLib.Handlers;
using ServerLib.Json.Classes;
using ServerLib.Json.Enums;
using ServerLib.Utilities;
using ServerLib.Utilities.Helpers;
using System.Collections.Concurrent;
using System.Text.RegularExpressions;

namespace ServerLib.Controllers
{
    public class AccountController
    {
        static AccountController()
        {
            if (!Directory.Exists("profiles")) { Directory.CreateDirectory("profiles"); }
            Accounts = new();
            ActiveAccountIds = new();
        }

        /// <summary>
        /// All accounts by account id. 0.5.0 (2026-12-01): loaded once at start and kept current by every write through
        /// this class (Save); lookups no longer re-read every account.json per call. Thread-safe.
        /// </summary>
        public static ConcurrentDictionary<string, Account> Accounts;

        /// <summary>Accounts logged in since the backend started (logout removes them). Lock it to iterate.</summary>
        public static List<string> ActiveAccountIds;

        public static void Init()
        {
            ReloadAccounts();
            int legacy = Accounts.Values.Count(a => !PasswordHash.IsHashed(a.PasswordHash));
            Debug.PrintInfo($"Initialization Done! {Accounts.Count} account(s)" +
                (legacy > 0 ? $", {legacy} with an old password format (converted at their next login)" : ""), "ACCOUNT");
        }

        /// <summary>Reads every profiles/*/account.json (start, or the console after editing files by hand).</summary>
        public static void ReloadAccounts()
        {
            foreach (var dir in Directory.GetDirectories("profiles"))
                LoadFrom(Path.Combine(dir, "account.json"));
        }

        static Account? LoadFrom(string file)
        {
            if (!File.Exists(file)) return null;
            try
            {
                var acc = JsonConvert.DeserializeObject<Account>(File.ReadAllText(file));
                if (acc == null || string.IsNullOrEmpty(acc.Aid)) return null;
                Accounts[acc.Aid] = acc;
                return acc;
            }
            catch (Exception ex)
            {
                Debug.PrintWarn($"{file} unreadable: {ex.Message}", "ACCOUNT");
                return null;
            }
        }

        public static IEnumerable<Account> AllAccounts() => Accounts.Values;

        /// <summary>Writes the account and keeps the cache current.</summary>
        public static void Save(Account account)
        {
            Accounts[account.Aid] = account;
            SaveHandler.SaveAccount(account.Aid, account);
        }

        static void MarkActive(string aid)
        {
            lock (ActiveAccountIds)
                if (!ActiveAccountIds.Contains(aid)) ActiveAccountIds.Add(aid);
        }

        /// <summary>Remove Session from ActiveAccounts. 0.5.0: also ends the login token, when one is given.</summary>
        public static void SessionLogout(string SessionId, string? token = null)
        {
            Debug.PrintDebug($"User with ID {SessionId} has logged out");
            lock (ActiveAccountIds) ActiveAccountIds.Remove(SessionId);
            if (!string.IsNullOrEmpty(token)) SessionController.Remove(token);
        }

        // ---------------------------------------------------------------- login

        /// <summary>Why a login failed: "FAILED" (wrong name/password), "LOCKED" (too many tries) or "BANNED" (Ban set).</summary>
        public sealed class LoginResult
        {
            public string? Aid;
            public string? Token;
            public string Error = "";
            public BanController.Ban? Ban;
            public Account? Account;
            public bool Ok => Aid != null;
        }

        sealed class Failures { public int Count; public DateTime First; public DateTime LockedUntil; }
        static readonly ConcurrentDictionary<string, Failures> LoginFailures = new();

        static Json.ServerConfig.SecurityConfig Security => ConfigController.Configs.Server?.Security ?? new Json.ServerConfig.SecurityConfig();

        /// <summary>
        /// 0.5.0 (2026-12-01): checks the password (old formats converted to PBKDF2 on success), bans and the login
        /// throttle, records the address/device/MACs and makes a session token.
        /// </summary>
        public static LoginResult LoginFull(Requests.Login? login, string? ip)
        {
            var result = new LoginResult { Error = "FAILED" };
            if (login == null || string.IsNullOrWhiteSpace(login.email) || string.IsNullOrEmpty(login.pass)) return result;
            string throttleKey = NetAddress.Normalize(ip) + "|" + login.email.Trim().ToLowerInvariant();
            if (LoginFailures.TryGetValue(throttleKey, out var f) && f.LockedUntil > DateTime.UtcNow)
            {
                result.Error = "LOCKED";
                return result;
            }
            var account = FindByUsernameAndPassword(login.email, login.pass);
            if (account == null)
            {
                var sec = Security;
                var entry = LoginFailures.GetOrAdd(throttleKey, _ => new Failures { First = DateTime.UtcNow });
                lock (entry)
                {
                    if (DateTime.UtcNow - entry.First > TimeSpan.FromMinutes(15)) { entry.Count = 0; entry.First = DateTime.UtcNow; }
                    if (++entry.Count >= Math.Max(3, sec.MaxLoginFailures))
                    {
                        entry.LockedUntil = DateTime.UtcNow.AddMinutes(Math.Max(1, sec.LoginLockMinutes));
                        entry.Count = 0;
                        Debug.PrintWarn($"Too many wrong passwords for {login.email} from {ip}: paused {sec.LoginLockMinutes} min", "ACCOUNT");
                    }
                }
                Debug.PrintInfo($"Login FAILED: {login.email} from {ip}", "ACCOUNT");
                return result;
            }
            LoginFailures.TryRemove(throttleKey, out _);
            result.Account = account;
            bool changed = BanController.RecordSeen(account, ip, login.device_id, login.macs);
            var ban = BanController.Check(account, ip, login.device_id, login.macs);
            if (ban == null && account.Permission == EPerms.Blocked)
                ban = new BanController.Ban { Type = "aid", Value = account.Aid, Reason = "Blocked by an admin", Until = 0 };
            if (ban != null)
            {
                if (changed) Save(account);
                result.Error = "BANNED";
                result.Ban = ban;
                Debug.PrintWarn($"Login refused (banned, {ban.ExpiryText()}): {account.Email} ({account.Aid}) from {ip}", "ACCOUNT");
                ServerEvents.RaiseStaffNotice($"Banned account {account.Email} tried to log in from {ip} (ban {ban.Id}, {ban.ExpiryText()})");
                return result;
            }
            account.LastLogin = TimeHelper.UnixTimeNow_Int();
            Save(account);
            MarkActive(account.Aid);
            result.Aid = account.Aid;
            result.Token = SessionController.Create(account.Aid, ip);
            Debug.PrintInfo($"Login Success: {account.Email} ({account.Aid}) from {ip}", "ACCOUNT");
            Utilities.ServerEvents.RaisePlayerLogin(account.Aid); // 2026-12-06: modding API v2
            return result;
        }

        /// <summary>Old entry point (launcher/web routes): AccountId | FAILED. 0.5.0: returns the session token.</summary>
        public static string Login(Requests.Login login)
        {
            var r = LoginFull(login, RequestContext.RemoteIp);
            return r.Ok ? r.Token! : "FAILED";
        }

        /// <summary>
        /// Register the Profile to the Server
        /// </summary>
        /// <returns>AccountId | ALREADY_IN_USE | INVALID | BANNED</returns>
        public static string Register(Requests.Register register)
        {
            if (register == null || string.IsNullOrWhiteSpace(register.email) || string.IsNullOrEmpty(register.pass)) return "INVALID";
            string name = register.email.Trim();
            if (UsernameProblem(name) != null) return "INVALID";
            lock (RegisterLock)
            {
                if (IsEmailAlreadyInUse(name))
                    return "ALREADY_IN_USE";
                if (BanController.Check(null, RequestContext.RemoteIp, register.device_id, register.macs) is BanController.Ban ban)
                {
                    Debug.PrintWarn($"Registration of {name} from {RequestContext.RemoteIp} refused: ban {ban.Id}", "ACCOUNT");
                    ServerEvents.RaiseStaffNotice($"Banned player tried to create the account {name} from {RequestContext.RemoteIp} (ban {ban.Id})");
                    return "BANNED";
                }
                string AccountID = Utils.CreateNewID();
                Account account = new()
                {
                    Aid = AccountID,
                    Id = Accounts.Count + 1,
                    Email = name,
                    Permission = EPerms.User,
                    PasswordHash = PasswordHash.Create(register.pass),
                    Created = TimeHelper.UnixTimeNow_Int()
                };
                BanController.RecordSeen(account, RequestContext.RemoteIp, register.device_id, register.macs);
                Save(account);
                Debug.PrintInfo("Register Success! " + AccountID, "ACCOUNT");
                return AccountID;
            }
        }

        static readonly object RegisterLock = new();

        static readonly Regex EmailPattern = new(@"^[^@\s]+@[^@\s]+\.[^@\s]+$", RegexOptions.Compiled);

        public static bool LooksLikeEmail(string? name) => name != null && EmailPattern.IsMatch(name.Trim());

        /// <summary>Null when the username can be used (3-32 characters, no spaces or control characters), else why not.</summary>
        public static string? UsernameProblem(string? name)
        {
            name = (name ?? "").Trim();
            if (name.Length < 3) return "The username must have at least 3 characters.";
            if (name.Length > 32) return "The username can have at most 32 characters.";
            if (name.Any(c => char.IsWhiteSpace(c) || char.IsControl(c))) return "The username cannot contain spaces.";
            return null;
        }

        /// <summary>The password as stored (0.5.0: always PBKDF2 of the client's MD5 hex).</summary>
        public static string StoredPassword(string pass) => PasswordHash.Create(pass);

        /// <summary>The account's password is this client hash (MD5 hex of the typed password). Old formats are converted.</summary>
        public static bool CheckPassword(Account account, string? clientHash)
        {
            if (account == null || string.IsNullOrEmpty(clientHash)) return false;
            if (PasswordHash.IsHashed(account.PasswordHash))
                return PasswordHash.Verify(account.PasswordHash, clientHash);
            // before 0.5.0: "password" = the client hash as is, or its MD5 again (custom.json useSha1)
            string? legacy = account.Password;
            if (string.IsNullOrEmpty(legacy)) return false;
            bool ok = PasswordHash.SameSecret(legacy, clientHash) || PasswordHash.SameSecret(legacy, CryptoHelper.Hash(clientHash));
            if (!ok) return false;
            account.PasswordHash = PasswordHash.Create(clientHash);
            account.Password = null;
            Save(account);
            Debug.PrintInfo($"Password of {account.Email} converted to PBKDF2", "ACCOUNT");
            return true;
        }

        /// <summary>Sets a new password (client hash). Ends the account's other sessions.</summary>
        public static void SetPassword(Account account, string clientHash, string? keepToken)
        {
            account.PasswordHash = PasswordHash.Create(clientHash);
            account.Password = null;
            account.PasswordResetRequested = false;
            Save(account);
            SessionController.RemoveAll(account.Aid, keepToken);
        }

        public static Account? FindAccountByEmail(string mail)
        {
            if (string.IsNullOrWhiteSpace(mail)) return null;
            mail = mail.Trim();
            return Accounts.Values.FirstOrDefault(a => a.Email == mail)
                ?? Accounts.Values.FirstOrDefault(a => string.Equals(a.Email, mail, StringComparison.OrdinalIgnoreCase));
        }

        private sealed class ResetCode
        {
            public string Code = "";
            public DateTime Expires;
            public int Attempts;
        }

        private static readonly Dictionary<string, ResetCode> ResetCodes = new(StringComparer.OrdinalIgnoreCase);
        private const int ResetCodeMinutes = 15;
        private const int ResetCodeAttempts = 5;

        /// <summary>
        /// Game login screen, "Forgot password": there is no mail server, so the reset code is printed on the server
        /// console (and log); whoever runs the server passes it on. Returns null on success, else the error text.
        /// </summary>
        public static string? RequestPasswordReset(string email)
        {
            var account = FindAccountByEmail(email);
            if (account == null)
                return "No account with this username.";
            string code = System.Security.Cryptography.RandomNumberGenerator.GetInt32(0, 1000000).ToString("000000");
            lock (ResetCodes)
                ResetCodes[account.Email] = new ResetCode { Code = code, Expires = DateTime.UtcNow.AddMinutes(ResetCodeMinutes) };
            Debug.PrintInfo($"Password reset code for {account.Email}: {code} (valid {ResetCodeMinutes} minutes)", "ACCOUNT");
            return null;
        }

        /// <summary>Second step of the reset: code from the server console + new password. Null on success.</summary>
        public static string? ResetPassword(string email, string code, string pass)
        {
            var account = FindAccountByEmail(email);
            if (account == null)
                return "No account with this username.";
            if (string.IsNullOrEmpty(pass))
                return "Enter a new password.";
            lock (ResetCodes)
            {
                if (!ResetCodes.TryGetValue(account.Email, out var entry) || entry.Expires < DateTime.UtcNow)
                {
                    ResetCodes.Remove(account.Email);
                    return "The reset code has expired. Request a new one.";
                }
                if (entry.Code != (code ?? "").Trim())
                {
                    if (++entry.Attempts >= ResetCodeAttempts)
                    {
                        ResetCodes.Remove(account.Email);
                        return "Wrong code. Too many attempts: request a new one.";
                    }
                    return "Wrong code.";
                }
                ResetCodes.Remove(account.Email);
            }
            SetPassword(account, pass, null);
            Debug.PrintInfo($"Password reset for {account.Email}", "ACCOUNT");
            ServerEvents.RaiseStaffNotice($"Password of {account.Email} was reset with a console reset code");
            return null;
        }

        /// <summary>The account with this username and password, or null. Exact name first, then without case.</summary>
        public static Account? FindByUsernameAndPassword(string mail, string passw)
        {
            if (string.IsNullOrWhiteSpace(mail) || string.IsNullOrEmpty(passw)) return null;
            string name = mail.Trim();
            var exact = Accounts.Values.Where(a => a.Email == name).ToList();
            foreach (var account in exact)
                if (CheckPassword(account, passw)) return account;
            if (exact.Count > 0) return null;
            foreach (var account in Accounts.Values.Where(a => string.Equals(a.Email, name, StringComparison.OrdinalIgnoreCase)))
                if (CheckPassword(account, passw)) return account;
            return null;
        }

        /// <summary>AccountId | null (kept for older callers).</summary>
        public static string? FindAccountIdByUsernameAndPassword(string mail, string passw) => FindByUsernameAndPassword(mail, passw)?.Aid;

        /// <summary>Another account already has this username (case-insensitive since 0.5.0).</summary>
        public static bool IsEmailAlreadyInUse(string mail, string? exceptAid = null)
        {
            if (string.IsNullOrWhiteSpace(mail)) return false;
            mail = mail.Trim();
            return Accounts.Values.Any(a => a.Aid != exceptAid && string.Equals(a.Email, mail, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// Check the Client character exist.
        /// </summary>
        public static bool ClientHasProfile(string SessionId)
        {
            var profile = CharacterController.GetCharacter(SessionId);
            if (profile != null)
                return true;
            Debug.PrintInfo($"New account {SessionId} logged in!");
            return false;
        }

        /// <summary>
        /// Find account data (cached; an account folder made while the backend runs is read once).
        /// </summary>
        public static Account? FindAccount(string SessionId)
        {
            if (string.IsNullOrEmpty(SessionId)) return null;
            if (Accounts.TryGetValue(SessionId, out var account)) return account;
            if (SessionId.IndexOfAny(new[] { '/', '\\', '.', ':' }) >= 0) return null;
            return LoadFrom($"profiles/{SessionId}/account.json");
        }

        /// <summary>
        /// Get the Reserved Nickname for the session/account: the nickname before a wipe, else the username.
        /// </summary>
        public static string GetReservedNickname(string SessionId)
        {
            var Account = FindAccount(SessionId);
            if (Account == null) return "";
            return !string.IsNullOrEmpty(Account.LastNickname) ? Account.LastNickname : Account.Email;
        }

        /// <summary>
        /// Get if Nickname is taken. 0.5.0: by another account's character (or the nickname another account had before
        /// a wipe), and with custom.json checkTakenNickname also by another account's username. The account of the
        /// current request (its own old nickname after a wipe) never counts.
        /// </summary>
        public static bool IsNicknameTaken(Requests.Nickname nickname, string? ownerAid = null)
        {
            if (nickname?.nickname == null) { return false; }
            string own = ownerAid ?? RequestContext.CurrentAid;
            string name = nickname.nickname.Trim();
            string? holder = CharacterController.AidOfNickname(name);
            if (holder != null && holder != own) return true;
            // 0.5.0 (profiles): stored characters keep their names, the account's own other characters included
            if (ProfilesController.StoredNicknameHolder(name) != null) return true;
            if (Accounts.Values.Any(a => a.Aid != own && string.Equals(a.LastNickname, name, StringComparison.OrdinalIgnoreCase)))
                return true;
            var custom = ConfigController.Configs.CustomSettings;
            if (custom?.Account?.CheckTakenNickname == true)
            {
                foreach (var acc in Accounts.Values)
                    if (acc.Aid != own && string.Equals(acc.Email, name, StringComparison.OrdinalIgnoreCase))
                        return true;
            }
            return false;
        }

        /// <summary>
        /// Validate a Nickname
        /// </summary>
        /// <returns>tooshort | taken | OK</returns>
        public static string ValidateNickname(Requests.Nickname nickname, string? ownerAid = null)
        {
            if (nickname?.nickname == null)
                return "taken";
            if (nickname.nickname.Trim().Length < 3)
                return "tooshort";
            if (IsNicknameTaken(nickname, ownerAid))
                return "taken";
            return "OK";
        }

        /// <summary>
        /// Check the Account are banned or not (rank Blocked or an active ban on the account)
        /// </summary>
        public static bool IsAccountBanned(string SessionId)
        {
            var Account = FindAccount(SessionId);
            if (Account == null) { return false; }
            return Account.Permission == EPerms.Blocked || BanController.Blocking(SessionId, null) != null;
        }

        /// <summary>
        /// Remove a directory if account exist
        /// </summary>
        /// <returns>OK | FAILED</returns>
        public static string RemoveAccount(string SessionId)
        {
            return DeleteAccount(SessionId);
        }

        /// <summary>
        /// Delete everything that this account was used for.
        /// </summary>
        /// <returns>OK | FAILED</returns>
        public static string DeleteAccount(string SessionId)
        {
            if (string.IsNullOrEmpty(SessionId) || SessionId.IndexOfAny(new[] { '/', '\\', '.', ':' }) >= 0) return "FAILED";
            if (Directory.Exists($"profiles/{SessionId}"))
            {
                Accounts.TryRemove(SessionId, out _);
                lock (ActiveAccountIds) ActiveAccountIds.Remove(SessionId);
                SessionController.RemoveAll(SessionId);
                CharacterController.Forget(SessionId);
                KeepAliveController.DeleteKeepAlive(SessionId);
                Directory.Delete($"profiles/{SessionId}", true);
                Debug.PrintInfo($"Account {SessionId} deleted", "ACCOUNT");
                return "OK";
            }
            return "FAILED";
        }

        // ---------------------------------------------------------------- account options (0.5.0)

        /// <summary>/client/account/username: null on success, else the error text.</summary>
        public static string? ChangeUsername(string aid, string? newName, string? password)
        {
            var account = FindAccount(aid);
            if (account == null) return "Not logged in.";
            if (!CheckPassword(account, password)) return "Wrong password.";
            newName = (newName ?? "").Trim();
            var problem = UsernameProblem(newName);
            if (problem != null) return problem;
            lock (RegisterLock)
            {
                if (IsEmailAlreadyInUse(newName, aid)) return "This username is already taken.";
                string old = account.Email;
                account.Email = newName;
                Save(account);
                Debug.PrintInfo($"Username {old} -> {newName} ({aid})", "ACCOUNT");
            }
            return null;
        }

        /// <summary>/client/account/password: null on success, else the error text.</summary>
        public static string? ChangePassword(string aid, string? oldPassword, string? newPassword, string? keepToken)
        {
            var account = FindAccount(aid);
            if (account == null) return "Not logged in.";
            if (!CheckPassword(account, oldPassword)) return "The current password is wrong.";
            if (string.IsNullOrEmpty(newPassword) || newPassword.Length < 8) return "Enter a new password.";
            if (PasswordHash.Verify(account.PasswordHash, newPassword)) return "The new password is the same as the old one.";
            SetPassword(account, newPassword, keepToken);
            Debug.PrintInfo($"Password changed by {account.Email}", "ACCOUNT");
            return null;
        }

        /// <summary>
        /// /client/account/wipe: backs up character.json to profiles/&lt;aid&gt;/backups/&lt;date&gt;/ and removes it; account,
        /// username, password, rank and dialogues stay. The old nickname is kept for the new character. Null on success.
        /// </summary>
        public static string? WipeCharacter(string aid, string? password)
        {
            var account = FindAccount(aid);
            if (account == null) return "Not logged in.";
            if (!CheckPassword(account, password)) return "Wrong password.";
            var (match, notInMatch) = MatchController.GetMatch(aid);
            if (!notInMatch) return "Leave the raid or the matching queue first.";
            var character = CharacterController.GetCharacter(aid);
            string path = SaveHandler.GetCharacterPath(aid);
            try
            {
                if (character != null) SaveHandler.SaveCharacter(aid, character);
                if (File.Exists(path))
                {
                    string dir = $"profiles/{aid}/backups/{DateTime.Now:yyyy-MM-dd_HH-mm-ss}";
                    Directory.CreateDirectory(dir);
                    File.Copy(path, Path.Combine(dir, "character.json"), true);
                    File.Delete(path);
                }
            }
            catch (Exception ex)
            {
                Debug.PrintError($"Wipe of {aid} failed: {ex.Message}", "ACCOUNT");
                return "The server could not wipe the character: " + ex.Message;
            }
            if (!string.IsNullOrEmpty(character?.Info?.Nickname)) account.LastNickname = character!.Info.Nickname;
            Save(account);
            CharacterController.Forget(aid);
            Debug.PrintInfo($"Character of {account.Email} ({aid}) wiped (backup in profiles/{aid}/backups)", "ACCOUNT");
            return null;
        }
    }
}
