using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Eve.Host;

internal static class OperatorConsole
{
    private sealed record Request(string Command, string Arguments, byte[]? Hash);
    private sealed record Response(bool Success, string Text);

    private const PipeOptions Options = PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly;

    internal static async Task<int> RunAsync(string pipeName, string[] args)
    {
        if (pipeName.Length == 0 || args.Length == 0)
        {
            Console.Error.WriteLine("Set EVE_OPS_PIPE and use --ops COMMAND [ARGUMENTS].");
            return 2;
        }
        try
        {
            var password = args[0] is "createaccount" or "passwd";
            if (password && args.Length != 2)
                throw new ArgumentException("Supply only the account name. The password is read from standard input.");
            var hash = password ? PasswordHash(args[1], ReadPassword()) : null;
            using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, Options);
            await pipe.ConnectAsync(5000);
            using var writer = new StreamWriter(pipe, leaveOpen: true) { AutoFlush = true };
            using var reader = new StreamReader(pipe);
            await writer.WriteLineAsync(JsonSerializer.Serialize(new Request(args[0], string.Join(' ', args.Skip(1)), hash)));
            var reply = JsonSerializer.Deserialize<Response>(await reader.ReadLineAsync() ?? throw new EndOfStreamException())
                ?? throw new InvalidDataException();
            Console.WriteLine(reply.Text);
            return reply.Success ? 0 : 1;
        }
        catch (ArgumentException error)
        {
            Console.Error.WriteLine(error.Message);
            return 2;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"Operator request failed ({error.GetType().Name}). Check the running host and EVE_OPS_PIPE.");
            return 1;
        }
    }

    private static string ReadPassword()
    {
        if (Console.IsInputRedirected) return Console.ReadLine() ?? throw new EndOfStreamException();
        var value = new StringBuilder();
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter) return value.ToString();
            if (key.Key == ConsoleKey.Backspace && value.Length > 0) value.Length--;
            else if (!char.IsControl(key.KeyChar)) value.Append(key.KeyChar);
        }
    }

    // machobase.PasswordHash lowercases the bytes after encoding, including for non-ASCII names.
    internal static byte[] PasswordHash(string name, string password)
    {
        if (password.Length == 0) throw new ArgumentException("Empty password.");
        var salt = Encoding.Unicode.GetBytes(name.Trim());
        for (var i = 0; i < salt.Length; i++)
            if (salt[i] is >= 65 and <= 90) salt[i] += 32;
        var input = Encoding.Unicode.GetBytes(password);
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        sha.AppendData(input);
        CryptographicOperations.ZeroMemory(input);
        sha.AppendData(salt);
        var digest = sha.GetHashAndReset();
        for (var i = 0; i < 1000; i++)
        {
            sha.AppendData(digest);
            sha.AppendData(salt);
            sha.GetHashAndReset(digest);
        }
        return digest;
    }

    internal static async Task ListenAsync(string pipeName, OperatorCommands commands, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, Options);
            try
            {
                await pipe.WaitForConnectionAsync(ct);
                using var reader = new StreamReader(pipe, leaveOpen: true);
                using var writer = new StreamWriter(pipe, leaveOpen: true) { AutoFlush = true };
                Response reply;
                try
                {
                    var request = JsonSerializer.Deserialize<Request>(await reader.ReadLineAsync(ct) ?? throw new EndOfStreamException())
                        ?? throw new InvalidDataException();
                    reply = new(true, await commands.ExecuteAsync(request.Command, request.Arguments, request.Hash, null, ct));
                }
                catch (ArgumentException error) { reply = new(false, error.Message); }
                catch (Exception error) { reply = new(false, $"Request failed ({error.GetType().Name})."); }
                await writer.WriteLineAsync(JsonSerializer.Serialize(reply).AsMemory(), ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (IOException) { /* The operator disconnected. */ }
        }
    }
}
