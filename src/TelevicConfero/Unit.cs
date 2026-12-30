namespace TelevicConfero
{
    /// <summary>Un poste sans fil et sa charge. Relire Units apres un evenement.</summary>
    public sealed class Unit
    {
        public string Serial { get; internal set; }

        /// <summary>Place du poste, 0 s'il n'est pas attribue.</summary>
        public int SeatNumber { get; internal set; }

        public bool IsOnline { get; internal set; }

        /// <summary>true s'il est alimente par USB.</summary>
        public bool OnExternalPower { get; internal set; }

        /// <summary>Charge en %, celle de la batterie la plus pleine. -1 si inconnue.</summary>
        public int Battery { get; internal set; }

        /// <summary>Charge de chaque batterie en %, -1 si absente ou inconnue.</summary>
        public int SlotA { get; internal set; }
        public int SlotB { get; internal set; }

        /// <summary>Autonomie estimee en minutes, -1 si inconnue.</summary>
        public int MinutesLeft { get; internal set; }

        public string Firmware { get; internal set; }

        internal Unit Copy() { return (Unit)MemberwiseClone(); }
    }
}
