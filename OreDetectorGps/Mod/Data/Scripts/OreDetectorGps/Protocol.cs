using ProtoBuf;

namespace OreDetectorGps
{
    public enum MessageKind
    {
        // Client to server: send me the state of every detector with lines
        Hello = 1,

        // Client to server: set N of a detector
        Set = 2,

        // Server to client: N and the lines of a detector
        State = 3,
    }

    [ProtoContract]
    public class Message
    {
        [ProtoMember(1)]
        public MessageKind Kind;

        [ProtoMember(2)]
        public long EntityId;

        [ProtoMember(3)]
        public int Count;

        [ProtoMember(4)]
        public string Text;
    }
}
