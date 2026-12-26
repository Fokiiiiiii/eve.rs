namespace Eve.Host.Tests;

public sealed class ReportingErrorWriterTests
{
    [Fact]
    public void Failures_are_reported_once_a_minute_and_every_line_is_still_written()
    {
        var clock = new Clock();
        var log = new StringWriter();
        var reported = new List<string>();
        var writer = new ReportingErrorWriter(log, (line, _) => reported.Add(line), clock);

        writer.WriteLine("eve-host: raffle 7 did not expire: timeout");
        writer.WriteLine("eve-host: raffle 8 did not expire: timeout");
        writer.WriteLine("eve-host: listening on 127.0.0.1:26010");
        writer.WriteLine("audit actor=0 command=cli.backupcheck result=failed");
        writer.WriteLine("[rpc-trace] error session=1 service=map");
        Assert.Equal(["eve-host: raffle 7 did not expire: timeout"], reported);

        clock.Now += 61;
        writer.WriteLine("eve-host: raffle 9 did not expire: timeout");
        writer.WriteLine("[strict-rpc] 1a session=4 method threw: x at map.GetY args=()\nSystem.InvalidOperationException: x");
        Assert.Equal(3, reported.Count);
        Assert.Equal(8, log.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
    }

    private sealed class Clock : TimeProvider
    {
        public long Now { get; set; }
        public override long TimestampFrequency => 1;
        public override long GetTimestamp() => Now;
    }
}
