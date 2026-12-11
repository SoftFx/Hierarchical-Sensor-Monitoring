using System;
using System.Collections.Generic;

namespace HSMServer.Model.ManagementApi.ProductLogs
{
    // The wire shapes of the sensors from logs (#2041).


    /// <summary>
    /// The sensors from logs of a product: the streams found in its logs, and the jobs that read them with how they ran.
    /// Running is false while no log store is configured (nothing reads the logs).
    /// </summary>
    public sealed record ProductLogSensorsDto
    {
        public Guid ProductId { get; init; }

        public bool Running { get; init; }

        public IReadOnlyList<ProductLogStreamDto> Streams { get; init; }

        public IReadOnlyList<ProductLogSensorJobDto> Jobs { get; init; }
    }


    /// <summary>A stream of a product's logs: posted under .logs/&lt;module&gt;/&lt;kind&gt;.</summary>
    public sealed record ProductLogStreamDto
    {
        public string Module { get; init; }

        public string Kind { get; init; }

        public string Class { get; init; }

        public string Tenant { get; init; }

        // The end of the last window with a line of the stream.
        public DateTime Seen { get; init; }

        public DateTime? LastLine { get; init; }
    }


    /// <summary>A job that reads the streams of a product's logs, in one storage class and tenant.</summary>
    public sealed record ProductLogSensorJobDto
    {
        public string Class { get; init; }

        public string Tenant { get; init; }

        // The product's log names the job reads.
        public IReadOnlyList<string> Names { get; init; }

        // The end of the last window the job posted; null before its first.
        public DateTime? PostedUpTo { get; init; }

        // The last error of the job or of its class and tenant, and when it is asked again; null while it runs.
        public string LastError { get; init; }

        public DateTime? NextAttempt { get; init; }
    }
}
