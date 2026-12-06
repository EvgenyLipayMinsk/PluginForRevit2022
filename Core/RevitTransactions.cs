using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;

namespace PluginForRevit2022.Core
{
    internal static class RevitTransactions
    {
        public static void Start(Transaction transaction) => RequireStarted(transaction.Start());
        public static void Start(SubTransaction transaction) => RequireStarted(transaction.Start());
        public static void Start(TransactionGroup group) => RequireStarted(group.Start());

        public static void CommitOrThrow(Transaction transaction) => RequireCommitted(transaction.Commit());
        public static void CommitOrThrow(SubTransaction transaction) => RequireCommitted(transaction.Commit());
        public static void AssimilateOrThrow(TransactionGroup group) => RequireCommitted(group.Assimilate());

        public static void Finish(Transaction transaction, bool dryRun, ICollection<string> failures = null)
        {
            if (failures != null && failures.Count > 0)
            {
                transaction.RollBack();
                throw new InvalidOperationException("Изменения не применены: " + string.Join("; ", failures.Distinct().Take(10)));
            }
            if (dryRun) transaction.RollBack();
            else CommitOrThrow(transaction);
        }

        private static void RequireStarted(TransactionStatus status)
        {
            if (status != TransactionStatus.Started)
                throw new InvalidOperationException($"Revit не начал транзакцию: статус {status}.");
        }

        private static void RequireCommitted(TransactionStatus status)
        {
            if (status != TransactionStatus.Committed)
                throw new InvalidOperationException($"Revit не применил изменения: статус {status}.");
        }
    }
}
