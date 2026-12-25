using System;
using System.Collections.Generic;
using System.Linq;

namespace Instante.Core
{
    internal sealed class RetentionPolicy
    {
        /// <summary>Por quantos meses preservar o histórico. Zero = sempre.</summary>
        public int Months = 6;

        /// <summary>
        /// Desde quando o histórico é preservado: o último ponto de referência antes do período, porque é dele que se
        /// reconstroem os dias seguintes. Assim, a versão atual de um arquivo nunca sai, por mais antiga que seja.
        /// </summary>
        public DateTime Floor(IEnumerable<Snapshot> snapshots, DateTime utcNow)
        {
            if (Months <= 0) return DateTime.MinValue;
            var limit = utcNow.AddMonths(-Months);
            return snapshots.Where(s => s.TimeUtc <= limit).Select(s => s.TimeUtc).DefaultIfEmpty(DateTime.MinValue).Max();
        }

        /// <summary>Apaga o que é anterior a "floor", menos as cópias manuais feitas em versões antigas do programa. Devolve se algo saiu.</summary>
        public static bool Trim(Repository repo, DateTime floor)
        {
            if (floor == DateTime.MinValue) return false;
            bool any = false;
            foreach (var s in repo.ListSnapshots().Where(s => s.TimeUtc < floor && !s.Manual)) { repo.DeleteSnapshot(s); any = true; }
            return repo.TrimJournal(floor) || any;
        }
    }
}
