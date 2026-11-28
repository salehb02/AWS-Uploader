using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace DevDude.AddressablesUploader.Cdn
{
    /// <summary>
    /// Purges uploaded object keys from a CDN or any cache in front of the bucket.
    /// Implement this to support another CDN.
    /// </summary>
    public interface ICdnPurger : IDisposable
    {
        string Name { get; }

        Task PurgeAsync(IReadOnlyCollection<string> objectKeys, CancellationToken cancellationToken = default);
    }
}
