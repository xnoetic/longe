using System.IO.Pipes;
using System.Security.Cryptography;

namespace Longe.Subprocess.Local;

public sealed partial class LocalSubprocessRuntime
{
    /// <summary>
    /// 命名管道服务端的延迟校验壳：载荷连接并回写归属令牌之前，任何读写都先
    /// 完成 connect+token 握手；令牌不匹配立即撕毁管道并失败，host 永远不向
    /// 未验证的对端暴露通道字节。
    /// </summary>
    private sealed class WindowsControlPipeStream : Stream
    {
        private readonly NamedPipeServerStream _pipe;
        private readonly byte[] _expectedToken;
        private readonly object _validationGate = new();
        private Task? _asyncValidation;
        private int _validated;

        public WindowsControlPipeStream(NamedPipeServerStream pipe, byte[] expectedToken)
        {
            _pipe = pipe;
            _expectedToken = expectedToken;
        }

        public override bool CanRead => _pipe.CanRead;
        public override bool CanWrite => _pipe.CanWrite;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
            EnsureValidated();
            _pipe.Flush();
        }

        public override async Task FlushAsync(CancellationToken cancellationToken)
        {
            await EnsureValidatedAsync(cancellationToken).ConfigureAwait(false);
            await _pipe.FlushAsync(cancellationToken).ConfigureAwait(false);
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            EnsureValidated();
            return _pipe.Read(buffer, offset, count);
        }

        public override int Read(Span<byte> buffer)
        {
            EnsureValidated();
            return _pipe.Read(buffer);
        }

        public override async Task<int> ReadAsync(
            byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            await EnsureValidatedAsync(cancellationToken).ConfigureAwait(false);
            return await _pipe.ReadAsync(buffer, offset, count, cancellationToken)
                .ConfigureAwait(false);
        }

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await EnsureValidatedAsync(cancellationToken).ConfigureAwait(false);
            return await _pipe.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            EnsureValidated();
            _pipe.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            EnsureValidated();
            _pipe.Write(buffer);
        }

        public override async Task WriteAsync(
            byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            await EnsureValidatedAsync(cancellationToken).ConfigureAwait(false);
            await _pipe.WriteAsync(buffer, offset, count, cancellationToken)
                .ConfigureAwait(false);
        }

        public override async ValueTask WriteAsync(
            ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await EnsureValidatedAsync(cancellationToken).ConfigureAwait(false);
            await _pipe.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _pipe.Dispose();
            }

            base.Dispose(disposing);
        }

        private void EnsureValidated()
        {
            if (Volatile.Read(ref _validated) == 1)
            {
                return;
            }

            lock (_validationGate)
            {
                if (_validated == 1)
                {
                    return;
                }

                if (_asyncValidation is not null)
                {
                    if (_asyncValidation.IsFaulted)
                    {
                        throw new IOException(
                            "subprocess control pipe ownership validation failed",
                            _asyncValidation.Exception);
                    }

                    // 加入在途的异步校验只能阻塞 Task——sync-over-async 被禁止；
                    // 该通道是单消费者协议，混用读写形态按违例拒绝。
                    throw new IOException(
                        "subprocess control pipe validation is already in progress");
                }

                if (_validated == 2)
                {
                    throw new IOException("subprocess control pipe ownership validation failed");
                }

                try
                {
                    _pipe.WaitForConnection();
                    ValidateTokenCore();
                    _validated = 1;
                }
                catch
                {
                    _validated = 2;
                    _pipe.Dispose();
                    throw;
                }
            }
        }

        private Task EnsureValidatedAsync(CancellationToken cancellation)
        {
            if (Volatile.Read(ref _validated) == 1)
            {
                return Task.CompletedTask;
            }

            lock (_validationGate)
            {
                if (_validated == 1)
                {
                    return Task.CompletedTask;
                }

                if (_asyncValidation is not null)
                {
                    return _asyncValidation;
                }

                if (_validated == 2)
                {
                    return Task.FromException(
                        new IOException("subprocess control pipe ownership validation failed"));
                }

                return _asyncValidation = ValidateAsync(cancellation);
            }
        }

        private async Task ValidateAsync(CancellationToken cancellation)
        {
            try
            {
                await _pipe.WaitForConnectionAsync(cancellation).ConfigureAwait(false);
                var token = new byte[_expectedToken.Length];
                var filled = 0;
                while (filled < token.Length)
                {
                    var read = await _pipe.ReadAsync(
                        token.AsMemory(filled), cancellation).ConfigureAwait(false);
                    if (read == 0)
                    {
                        throw new IOException(
                            "subprocess control pipe closed before ownership validation");
                    }

                    filled += read;
                }

                RejectUnlessTokenMatches(token);
                Volatile.Write(ref _validated, 1);
            }
            catch
            {
                Volatile.Write(ref _validated, 2);
                _pipe.Dispose();
                throw;
            }
        }

        private void ValidateTokenCore()
        {
            var token = new byte[_expectedToken.Length];
            var filled = 0;
            while (filled < token.Length)
            {
                var read = _pipe.Read(token, filled, token.Length - filled);
                if (read == 0)
                {
                    throw new IOException(
                        "subprocess control pipe closed before ownership validation");
                }

                filled += read;
            }

            RejectUnlessTokenMatches(token);
        }

        private void RejectUnlessTokenMatches(byte[] token)
        {
            if (!CryptographicOperations.FixedTimeEquals(token, _expectedToken))
            {
                throw new IOException("subprocess control pipe peer failed ownership validation");
            }
        }
    }
}
