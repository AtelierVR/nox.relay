using System;
using Logger = Nox.CCK.Utils.Logger;

namespace Nox.Relay.Core.Connectors {
	/// <summary>
	/// Re-assembles the relay frames out of a byte stream: each message is prefixed with a big-endian
	/// uint16 holding its total length, header included.
	/// <para>
	/// Used by the stream-oriented transports: one receives one frame per chunk in theory, but a chunk
	/// may carry a partial frame or several of them, so the bytes have to be accumulated.
	/// </para>
	/// </summary>
	internal sealed class RelayFrameReader {
		private const int LENGTH_FIELD_SIZE = 2;
		private const int MIN_MESSAGE_SIZE  = 5; // length(2) + state(2) + type(1)
		private const int INITIAL_CAPACITY  = 8 * 1024;

		private readonly string  _tag;
		private readonly string  _source;
		private          byte[]  _buffer = new byte[INITIAL_CAPACITY];
		private          int     _length;
		private          bool    _desynced;

		/// <param name="tag">Log tag of the owning connector.</param>
		/// <param name="source">Label of the stream, for the desync message.</param>
		public RelayFrameReader(string tag, string source) {
			_tag    = tag;
			_source = source;
		}

		public bool IsDesynced
			=> _desynced;

		public void Append(byte[] chunk, int count) {
			if (_desynced || count <= 0)
				return;

			var required = _length + count;
			if (required > _buffer.Length) {
				var capacity = _buffer.Length;
				while (capacity < required)
					capacity *= 2;
				Array.Resize(ref _buffer, capacity);
			}

			Array.Copy(chunk, 0, _buffer, _length, count);
			_length = required;
		}

		/// <summary>
		/// Extracts the leading frame when it is complete. Returns <c>false</c>, without dropping
		/// anything, when it is still incomplete: that is the normal case on a stream.
		/// </summary>
		public bool TryTakeFrame(out byte[] frame) {
			frame = null;

			if (_desynced || _length < LENGTH_FIELD_SIZE)
				return false;

			var msgLen = (_buffer[0] << 8) | _buffer[1];

			if (msgLen < MIN_MESSAGE_SIZE) {
				// Alignment lost: the frame boundary cannot be found again. The stream is abandoned
				// rather than logging on every chunk.
				_desynced = true;
				_length   = 0;
				Logger.LogError($"Invalid message length prefix ({msgLen}) on {_source}; the rest of the stream is ignored.", tag: _tag);
				return false;
			}

			if (_length < msgLen)
				return false;

			frame = new byte[msgLen];
			Array.Copy(_buffer, 0, frame, 0, msgLen);

			_length -= msgLen;
			if (_length > 0)
				Array.Copy(_buffer, msgLen, _buffer, 0, _length);

			return true;
		}
	}
}
