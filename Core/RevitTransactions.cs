using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;

namespace PluginForRevit2022.Core
{
    internal sealed class RevitTransactionException : InvalidOperationException
    {
        public RevitTransactionException(string message, TransactionStatus status) : base(message) => Status = status;

        public TransactionStatus Status { get; }
    }

    internal sealed class ModelTransaction : IDisposable
    {
        private readonly Transaction _transaction;
        private readonly string _name;

        private ModelTransaction(Transaction transaction, string name)
        {
            _transaction = transaction;
            _name = name;
        }

        public static ModelTransaction Start(Document document, string name)
        {
            var transaction = new Transaction(document, name);
            try
            {
                RevitTransactions.Start(transaction);
                return new ModelTransaction(transaction, name);
            }
            catch
            {
                transaction.Dispose();
                throw;
            }
        }

        /// <summary>Подключает обработчик предупреждений Revit при фиксации транзакции.
        /// silent: после отката ошибки очищаются и не показываются диалогом (вызов из MCP).</summary>
        public void SetFailuresPreprocessor(IFailuresPreprocessor preprocessor, bool silent = false)
        {
            FailureHandlingOptions options = _transaction.GetFailureHandlingOptions();
            options.SetFailuresPreprocessor(preprocessor);
            if (silent)
            {
                options.SetClearAfterRollback(true);
                options.SetForcedModalHandling(false);
            }
            _transaction.SetFailureHandlingOptions(options);
        }

        public void Commit()
        {
            RevitTransactions.CommitOrThrow(_transaction);
            PluginLog.Info("transaction.commit", _name);
        }

        public void Dispose()
        {
            try
            {
                if (_transaction.GetStatus() == TransactionStatus.Started)
                {
                    TransactionStatus status = _transaction.RollBack();
                    if (status == TransactionStatus.RolledBack) PluginLog.Info("transaction.rollback", _name);
                    else PluginLog.Warn("transaction.rollback", $"{_name}: статус {status}.");
                }
            }
            finally
            {
                _transaction.Dispose();
            }
        }
    }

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
                throw new RevitTransactionException($"Revit не начал транзакцию: статус {status}.", status);
        }

        private static void RequireCommitted(TransactionStatus status)
        {
            if (status != TransactionStatus.Committed)
                throw new RevitTransactionException($"Revit не применил изменения: статус {status}.", status);
        }
    }
}
