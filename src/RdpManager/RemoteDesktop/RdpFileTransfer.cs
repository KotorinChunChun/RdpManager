using System.Text;
using RdpManager.FileTransfer;

namespace RdpManager.RemoteDesktop;

internal sealed class RdpFileTransfer(Func<string, byte[]?, Task<byte[]>> request, string downloadFolder)
{
    private bool _awaitingDownloadAck;

    internal async Task<string> SendAsync(string source, CancellationToken cancellation,
        Action<string, long, long>? progress = null, Guid? ticket = null)
    {
        var input = new FileDropStorage.Source(source);
        var buffer = new byte[FileDropStorage.ChunkSize];
        byte[] header = [.. Encoding.ASCII.GetBytes($"{ticket ?? Guid.NewGuid():N}\n"),
            .. FileDropStorage.EncodeHeader(Path.GetFileName(source), input.Length)];
        try
        {
            cancellation.ThrowIfCancellationRequested();
            byte[] previousResult = await request("FBEGIN", header);
            if (previousResult.Length != 0)
                return Encoding.UTF8.GetString(previousResult);
            progress?.Invoke(Path.GetFileName(source), 0, input.Length);
            int count;
            while ((count = await Task.Run(() => input.Read(buffer, 0, buffer.Length), cancellation)) > 0)
            {
                cancellation.ThrowIfCancellationRequested();
                await request("FWRITE", count == buffer.Length ? buffer : buffer[..count]);
                progress?.Invoke(Path.GetFileName(source), input.Position, input.Length);
            }
            cancellation.ThrowIfCancellationRequested();
            return Encoding.UTF8.GetString(await request("FFINISH", null));
        }
        catch
        {
            await CancelAsync();
            throw;
        }
    }

    internal async Task<string?> ReceiveAsync(CancellationToken cancellation, Action<string, long, long>? progress = null)
    {
        cancellation.ThrowIfCancellationRequested();
        if (_awaitingDownloadAck)
        {
            await request("FACK", null);
            _awaitingDownloadAck = false;
        }
        string saved;
        try
        {
            cancellation.ThrowIfCancellationRequested();
            var header = await request("FTAKE2", null);
            if (header.Length == 0)
                return null;
            using var file = FileDropStorage.BeginReceive(header, downloadFolder);
            string name = Encoding.UTF8.GetString(header).Split('\n', 2)[1];
            progress?.Invoke(name, 0, file.Length);
            byte[] data;
            do
            {
                cancellation.ThrowIfCancellationRequested();
                data = await request("FREAD", null);
                if (data.Length > 0)
                    file.Write(data);
                progress?.Invoke(name, file.Received, file.Length);
            } while (data.Length != 0);
            cancellation.ThrowIfCancellationRequested();
            saved = file.Complete();
        }
        catch
        {
            await CancelAsync();
            throw;
        }
        _awaitingDownloadAck = true;
        try
        {
            await request("FACK", null);
            _awaitingDownloadAck = false;
        }
        catch (InvalidOperationException)
        {
            // The local file is complete. A later receive can retry the acknowledgement without copying it again.
        }
        return saved;
    }

    private async Task CancelAsync()
    {
        try { await request("FCANCEL", null); }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or System.Runtime.InteropServices.COMException) { }
    }
}
