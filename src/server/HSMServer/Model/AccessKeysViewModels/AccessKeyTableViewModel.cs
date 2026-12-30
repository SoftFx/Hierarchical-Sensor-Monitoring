using HSMServer.Model.Authentication;
using System.Collections.Generic;
using System.Linq;

namespace HSMServer.Model.AccessKeysViewModels;

public sealed class AccessKeyTableViewModel
{
    public bool FullTable { get; init; }

    public List<AccessKeyViewModel> Keys { get; init; }

    // Every key table goes through here: a key that gets the log settings is shown to administrators only (#2034).
    public IEnumerable<AccessKeyViewModel> KeysFor(User user) => Keys.Where(k => user.IsAdmin || !k.CanSendLogs);
}