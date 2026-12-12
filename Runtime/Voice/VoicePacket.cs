namespace Nox.Relay.Runtime.Voice {
	/// <summary>
	/// One slot of a voice stream: the encoded payload, the slot it holds in the sender's timeline and when
	/// it was captured. The sender numbers the slots, the transport carries them, the receiver plays them in
	/// that order, so a lost or late datagram leaves a hole instead of shifting every later frame.
	/// </summary>
	public readonly struct VoicePacket {
		/// <summary>Encoded audio (Opus), empty when the slot is an announced silence.</summary>
		public readonly byte[] Payload;

		/// <summary>Slot in the sender's timeline, starting at 0 for a stream.</summary>
		public readonly int FrameIndex;

		/// <summary>Seconds since the stream started.</summary>
		public readonly double Timestamp;

		public VoicePacket(byte[] payload, int frameIndex, double timestamp) {
			Payload    = payload;
			FrameIndex = frameIndex;
			Timestamp  = timestamp;
		}

		public bool IsSilence
			=> Payload is not { Length: > 0 };

		public static VoicePacket Silence(int frameIndex, double timestamp)
			=> new(null, frameIndex, timestamp);
	}
}
