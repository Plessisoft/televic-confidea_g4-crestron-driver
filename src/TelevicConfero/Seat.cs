namespace TelevicConfero
{
    /// <summary>Etat d'une place. Les objets renvoyes ne changent plus : relire Seats apres un evenement.</summary>
    public sealed class Seat
    {
        public int Number { get; internal set; }
        public bool MicrophoneOn { get; internal set; }
        public bool RequestingToSpeak { get; internal set; }

        /// <summary>delegate, chairperson, vip ou listener</summary>
        public string Role { get; internal set; }

        internal Seat Copy() { return (Seat)MemberwiseClone(); }
    }
}
