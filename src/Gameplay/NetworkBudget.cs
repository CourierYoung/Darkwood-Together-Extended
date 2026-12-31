#nullable disable
namespace DarkwoodTogether
{
    // Pace large transfers per connection. Keep the transport's queue limits and timers.
    internal sealed class BulkPace
    {
        internal bool Waiting { get; private set; }
        internal int Stops { get; private set; }
        internal long Largest { get; private set; }
        internal bool Sample(int bytes,int frames)
        {
            if(bytes>Largest)Largest=bytes;
            if(Waiting)
            {
                if(bytes<=65536 && frames<=32)Waiting=false;
            }
            else if(bytes>=262144 || frames>=128)
            {
                Waiting=true;Stops++;
            }
            return Waiting;
        }
    }
}
