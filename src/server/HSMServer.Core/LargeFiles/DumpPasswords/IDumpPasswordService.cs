using HSMServer.Core.TableOfChanges;
using System;
using System.Collections.Generic;

namespace HSMServer.Core.LargeFiles.DumpPasswords
{
    /// <summary>
    /// One version of a product's dump password (ADR-0022 point 13). <see cref="ToString"/> never prints the value, so the
    /// record is safe in a log line or an exception text.
    /// </summary>
    public sealed record DumpPasswordVersion(int Version, string Password, DateTime SetUtc, string SetBy, DateTime? RetiredUtc)
    {
        /// <summary>True once no archive carries this replaced version; it stays readable until the retention ends.</summary>
        public bool IsRetired => RetiredUtc is not null;

        public override string ToString() => $"dump password version {Version} (set {SetUtc:u} by {SetBy}{(RetiredUtc is null ? "" : $", retired {RetiredUtc:u}")})";
    }


    public enum DumpPasswordSetOutcome : byte
    {
        Set,

        /// <summary>A typed password shorter than <see cref="DumpPasswordRules.MinTypedLength"/>.</summary>
        TooShort,

        /// <summary>A typed password with a character outside printable ASCII.</summary>
        NotPrintableAscii,

        /// <summary>A password longer than <see cref="DumpPasswordRules.MaxLength"/>.</summary>
        TooLong,

        ProductUnknown,

        /// <summary>The product is not a root product: the password belongs to the root, whose archives it protects.</summary>
        NotRootProduct,

        /// <summary>
        /// The stored row of the product's passwords cannot be read: a new password would overwrite the versions it holds,
        /// so nothing is stored until an administrator has looked at the configuration database.
        /// </summary>
        StoredRowUnreadable,

        /// <summary>A typed password made of spaces only (#2111).</summary>
        Blank,
    }


    public sealed record DumpPasswordSetResult(DumpPasswordSetOutcome Outcome, int Version)
    {
        public bool IsOk => Outcome == DumpPasswordSetOutcome.Set;
    }


    /// <summary>The rules of a dump password: what is generated and what a person may type.</summary>
    public static class DumpPasswordRules
    {
        public const int GeneratedLength = 24;

        public const int MinTypedLength = 16;

        /// <summary>
        /// The longest password a person may type: 7-Zip opens a WinZip AES zip only under a password of at most 99
        /// characters (it answers "Wrong password" from 100 on, #2135). Checked when a new password is set, never against
        /// stored versions: a longer password saved before keeps working for its archives and is still shown.
        /// </summary>
        public const int MaxLength = 99;

        /// <summary>Letters and digits only: nothing an archiver encodes differently, nothing hard to type.</summary>
        public const string GeneratedAlphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";
    }


    /// <summary>
    /// The dump passwords of products, stored as they are in the configuration database apart from the product entity, so
    /// the value never reaches a product model, a view model, a change set or an API answer. Read only by the archive
    /// builder and by the signed-in settings page of a Manager or an admin.
    /// </summary>
    public interface IDumpPasswordService
    {
        /// <summary>Raised after a new version is stored durably: (product, version).</summary>
        event Action<Guid, int> PasswordChanged;

        /// <summary>The version new archives of the product are built under; null when the product has none.</summary>
        DumpPasswordVersion GetCurrent(Guid productId);

        /// <summary>A kept version (current or replaced and not yet removed); null when it is not kept.</summary>
        DumpPasswordVersion GetVersion(Guid productId, int version);

        /// <summary>Every kept version, newest first: what the settings page shows to a Manager or an admin.</summary>
        IReadOnlyList<DumpPasswordVersion> GetVersions(Guid productId);

        /// <summary>True when the product has a current version; false also when its passwords cannot be read.</summary>
        bool HasPassword(Guid productId);

        /// <summary>
        /// True when the stored row of the product's passwords could not be read at load: its passwords are unavailable
        /// (not unset), and <see cref="SetPassword"/> refuses to overwrite the row.
        /// </summary>
        bool IsUnreadable(Guid productId);

        /// <summary>The products that have a dump password: the builder retires their replaced versions after a restart.</summary>
        IReadOnlyCollection<Guid> GetProductIds();

        /// <summary>
        /// Stores a new version (past both the highest kept version and the highest version an archive of the product carries)
        /// durably, then writes "dump password changed" to the journal without any value. A password can be replaced, never
        /// cleared. Throws when the configuration database cannot be written or the archives cannot be listed.
        /// </summary>
        DumpPasswordSetResult SetPassword(Guid productId, string password, bool generated, InitiatorInfo initiator);

        /// <summary>A new password of <see cref="DumpPasswordRules.GeneratedLength"/> characters from a cryptographic generator.</summary>
        string Generate();

        /// <summary>Marks a replaced version as no longer carried by any archive; kept readable until the retention ends.</summary>
        void MarkRetired(Guid productId, int version, DateTime utc);

        /// <summary>
        /// Removes replaced versions retired for longer than the retention; returns how many were removed. A version in
        /// <paramref name="carried"/> (the (product, version) pairs the packed archives carry, from one listing) is kept.
        /// </summary>
        int RemoveExpired(DateTime nowUtc, IReadOnlySet<(Guid ProductId, int Version)> carried);

        /// <summary>Removes every version of a product (with the product).</summary>
        void RemoveProduct(Guid productId);
    }
}
