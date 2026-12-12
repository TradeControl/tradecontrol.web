#define DEBUG

using System;
using System.Data;
using System.Linq;
using System.Threading.Tasks;
using System.Text;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;

using TradeControl.Web.Areas.Identity.Data;
using TradeControl.Web.Models;
using TradeControl.Web.Pages.Tax.Hub.Models;

namespace TradeControl.Web.Data
{
    public partial class NodeContext : IdentityDbContext<TradeControlWebUser>
    {
        #region Procedure Datasets
        public virtual DbSet<Cash_proc_CodeDefaults> Cash_CodeDefaults { get; set; }
        public virtual DbSet<Object_proc_WorkFlow> Object_WorkFlow { get; set; }
        #endregion

        #region Cash Accounts
        public async Task<string> CurrentAccount()
        {
            try
            {
                var _cashSubjectCode = new SqlParameter()
                {
                    ParameterName = "@AccountCode",
                    SqlDbType = System.Data.SqlDbType.VarChar,
                    Direction = System.Data.ParameterDirection.Output,
                    Size = 10
                };

                using (SqlConnection _connection = new (Database.GetConnectionString()))
                {
                    _connection.Open();
                    using (SqlCommand _command = _connection.CreateCommand())
                    {
                        _command.CommandText = "Cash.proc_CurrentAccount";
                        _command.CommandType = CommandType.StoredProcedure;
                        _command.Parameters.Add(_cashSubjectCode);

                        await _command.ExecuteNonQueryAsync();
                    }
                    _connection.Close();
                }

                return (string)_cashSubjectCode.Value;
            }
            catch (Exception e)
            {
                await ErrorLog(e);
                return string.Empty;
            }
        }

        public async Task<string> ReserveAccount()
        {
                try
                {
                    var _cashSubjectCode = new SqlParameter()
                    {
                        ParameterName = "@AccountCode",
                        SqlDbType = System.Data.SqlDbType.VarChar,
                        Direction = System.Data.ParameterDirection.Output,
                        Size = 10
                    };

                    using (SqlConnection _connection = new (Database.GetConnectionString()))
                    {
                        _connection.Open();
                        using (SqlCommand _command = _connection.CreateCommand())
                        {
                            _command.CommandText = "Cash.proc_ReserveAccount";
                            _command.CommandType = CommandType.StoredProcedure;
                            _command.Parameters.Add(_cashSubjectCode);

                            await _command.ExecuteNonQueryAsync();
                        }
                        _connection.Close();
                    }

                    return (string)_cashSubjectCode.Value;
                }
                catch (Exception e)
                {
                    await ErrorLog(e);
                    return string.Empty;
                }
        }

        public async Task<bool> AssetReversal(
            string paymentCode,
            short periods = 5,
            short months = 12,
            DateTime? startOn = null,
            string? paymentReference = null)
        {
            try
            {
                var _paymentCode = new SqlParameter() {
                    ParameterName = "@PaymentCode",
                    SqlDbType = SqlDbType.NVarChar,
                    Direction = ParameterDirection.Input,
                    Size = 20,
                    Value = paymentCode
                };

                var _periods = new SqlParameter() {
                    ParameterName = "@Periods",
                    SqlDbType = SqlDbType.SmallInt,
                    Direction = ParameterDirection.Input,
                    Value = periods
                };

                var _months = new SqlParameter() {
                    ParameterName = "@Months",
                    SqlDbType = SqlDbType.SmallInt,
                    Direction = ParameterDirection.Input,
                    Value = months
                };

                var _startOn = new SqlParameter() {
                    ParameterName = "@StartOn",
                    SqlDbType = SqlDbType.DateTime,
                    Direction = ParameterDirection.Input,
                    Value = startOn.HasValue ? startOn.Value : DBNull.Value
                };

                var _paymentReference = new SqlParameter() {
                    ParameterName = "@PaymentReference",
                    SqlDbType = SqlDbType.NVarChar,
                    Direction = ParameterDirection.Input,
                    Size = 50,
                    Value = string.IsNullOrWhiteSpace(paymentReference) ? DBNull.Value : paymentReference
                };

                using (SqlConnection _connection = new(Database.GetConnectionString()))
                {
                    _connection.Open();

                    using (SqlCommand _command = _connection.CreateCommand())
                    {
                        _command.CommandText = "Cash.proc_AssetReversal";
                        _command.CommandType = CommandType.StoredProcedure;
                        _command.Parameters.Add(_paymentCode);
                        _command.Parameters.Add(_periods);
                        _command.Parameters.Add(_months);
                        _command.Parameters.Add(_startOn);
                        _command.Parameters.Add(_paymentReference);

                        var result = await _command.ExecuteNonQueryAsync();
                        return result != 0;
                    }
                }
            }
            catch (Exception e)
            {
                await ErrorLog(e);
                return false;
            }
        }

        public async Task<NodeEnum.CoinType> CoinType()
        {
            try
            {
                var _coinTypeCode = new SqlParameter()
                {
                    ParameterName = "@CoinTypeCode",
                    SqlDbType = System.Data.SqlDbType.SmallInt,
                    Direction = System.Data.ParameterDirection.Output
                };

                using (SqlConnection _connection = new (Database.GetConnectionString()))
                {
                    _connection.Open();
                    using (SqlCommand _command = _connection.CreateCommand())
                    {
                        _command.CommandText = "Cash.proc_CoinType";
                        _command.CommandType = CommandType.StoredProcedure;
                        _command.Parameters.Add(_coinTypeCode);

                        await _command.ExecuteNonQueryAsync();
                    }
                    _connection.Close();
                }

                return (NodeEnum.CoinType)_coinTypeCode.Value;
            }
            catch (Exception e)
            {
                await ErrorLog(e);
                return NodeEnum.CoinType.Fiat;
            }
        }

        public Task<bool> PostAsset(string paymentCode)
        {
            return Task.Run(() =>
            {
                try
                {
                    var entry = Cash_tbPayments.Where(t => t.PaymentCode == paymentCode).FirstOrDefault();

                    if (entry == null)
                        return false;
                    else
                    {
                        entry.PaymentStatusCode = (short)NodeEnum.PaymentStatus.Posted;
                        return true;
                    }

                }
                catch (Exception e)
                {
                    _ = ErrorLog(e);
                    return false;
                }
            });
        }
        public async Task<string> NextPaymentCode()
        {
            try
            {
                var _paymentCode = new SqlParameter()
                {
                    ParameterName = "@PaymentCode",
                    SqlDbType = System.Data.SqlDbType.VarChar,
                    Direction = System.Data.ParameterDirection.Output,
                    Size = 20
                };

                using (SqlConnection _connection = new (Database.GetConnectionString()))
                {
                    _connection.Open();
                    using (SqlCommand _command = _connection.CreateCommand())
                    {
                        _command.CommandText = "Cash.proc_NextPaymentCode";
                        _command.CommandType = CommandType.StoredProcedure;
                        _command.Parameters.Add(_paymentCode);

                        await _command.ExecuteNonQueryAsync();
                    }
                    _connection.Close();
                }

                return (string)_paymentCode.Value;
            }
            catch (Exception e)
            {
                await ErrorLog(e);
                return string.Empty;
            }
        }


        public async Task<string> AddPayment(
            string subjectCode,
            string accountCode,
            string cashCode,
            DateTime paidOn,
            decimal toPay,
            string? parentSubjectCode = null)
        {
            try
            {
                var _subjectCode = new SqlParameter() {
                    ParameterName = "@SubjectCode",
                    SqlDbType = SqlDbType.VarChar,
                    Direction = ParameterDirection.Input,
                    Size = 50,
                    Value = subjectCode
                };

                var _accountCode = new SqlParameter() {
                    ParameterName = "@AccountCode",
                    SqlDbType = SqlDbType.VarChar,
                    Direction = ParameterDirection.Input,
                    Size = 10,
                    Value = accountCode
                };

                var _cashCode = new SqlParameter() {
                    ParameterName = "@CashCode",
                    SqlDbType = SqlDbType.VarChar,
                    Direction = ParameterDirection.Input,
                    Size = 50,
                    Value = cashCode
                };

                var _paidOn = new SqlParameter() {
                    ParameterName = "@PaidOn",
                    SqlDbType = SqlDbType.DateTime,
                    Direction = ParameterDirection.Input,
                    Value = paidOn.Date
                };

                var _toPay = new SqlParameter() {
                    ParameterName = "@ToPay",
                    SqlDbType = SqlDbType.Decimal,
                    Size = 18,
                    Precision = 5,
                    Direction = ParameterDirection.Input,
                    Value = toPay
                };

                var _paymentReference = new SqlParameter() {
                    ParameterName = "@PaymentReference",
                    SqlDbType = SqlDbType.VarChar,
                    Direction = ParameterDirection.Input,
                    Size = 50,
                    Value = DBNull.Value
                };

                var _paymentCode = new SqlParameter() {
                    ParameterName = "@PaymentCode",
                    SqlDbType = SqlDbType.VarChar,
                    Direction = ParameterDirection.Output,
                    Size = 20
                };

                var _parentSubjectCode = new SqlParameter() {
                    ParameterName = "@ParentSubjectCode",
                    SqlDbType = SqlDbType.VarChar,
                    Direction = ParameterDirection.Input,
                    Size = 50,
                    Value = string.IsNullOrWhiteSpace(parentSubjectCode)
                        ? DBNull.Value
                        : parentSubjectCode.Trim()
                };

                using (SqlConnection _connection = new(Database.GetConnectionString()))
                {
                    _connection.Open();
                    using (SqlCommand _command = _connection.CreateCommand())
                    {
                        _command.CommandText = "Cash.proc_PaymentAdd";
                        _command.CommandType = CommandType.StoredProcedure;
                        _command.Parameters.Add(_subjectCode);
                        _command.Parameters.Add(_accountCode);
                        _command.Parameters.Add(_cashCode);
                        _command.Parameters.Add(_paidOn);
                        _command.Parameters.Add(_toPay);
                        _command.Parameters.Add(_paymentReference);
                        _command.Parameters.Add(_paymentCode);
                        _command.Parameters.Add(_parentSubjectCode);

                        await _command.ExecuteNonQueryAsync();
                    }
                    _connection.Close();
                }

                return (string)_paymentCode.Value;
            }
            catch (Exception e)
            {
                await ErrorLog(e);
                return string.Empty;
            }
        }

        public async Task<bool> CashAccountRebuild()
        {
            try
            {
                using SqlConnection connection = new(Database.GetConnectionString());
                await connection.OpenAsync();

                using SqlCommand command = connection.CreateCommand();
                command.CommandText = "Cash.proc_AccountRebuild";
                command.CommandType = CommandType.StoredProcedure;

                var result = await command.ExecuteNonQueryAsync();
                return result != 0;
            }
            catch (Exception e)
            {
                await ErrorLog(e);
                return false;
            }
        }
        #endregion

        #region Cash Codes
        public async Task<decimal> VatBalance()
        {
            try
            {
                var _balanceParam = new SqlParameter()
                {
                    ParameterName = "@Balance",
                    SqlDbType = System.Data.SqlDbType.Decimal,
                    Direction = System.Data.ParameterDirection.Output,
                    Size = 18,
                    Precision = 5
                };

                using (SqlConnection _connection = new (Database.GetConnectionString()))
                {
                    _connection.Open();
                    using (SqlCommand _command = _connection.CreateCommand())
                    {
                        _command.CommandText = "Cash.proc_VatBalance";
                        _command.CommandType = CommandType.StoredProcedure;
                        _command.Parameters.Add(_balanceParam);

                        await _command.ExecuteNonQueryAsync();
                    }
                    _connection.Close();
                }

                return (decimal)_balanceParam.Value;
            }
            catch (Exception e)
            {
                await ErrorLog(e);
                return 0;
            }
        }
        #endregion

        #region Profiles
        public async Task<string> CompanyName()
        {
            try
            {
                var _accountName = new SqlParameter()
                {
                    ParameterName = "@SubjectName",
                    SqlDbType = System.Data.SqlDbType.VarChar,
                    Direction = System.Data.ParameterDirection.Output,
                    Size = 255
                };

                using (SqlConnection _connection = new (Database.GetConnectionString()))
                {
                    _connection.Open();
                    using (SqlCommand _command = _connection.CreateCommand())
                    {
                        _command.CommandText = "App.proc_CompanyName";
                        _command.CommandType = CommandType.StoredProcedure;
                        _command.Parameters.Add(_accountName);

                        await _command.ExecuteNonQueryAsync();
                    }
                    _connection.Close();
                }

                return _accountName.Value != DBNull.Value ? (string)_accountName.Value : string.Empty;

            }
            catch (Exception e)
            {
                await ErrorLog(e);
                return string.Empty;
            }
        }

        public async Task<string> GetUserId(string aspnetId)
        {
            if (string.IsNullOrWhiteSpace(aspnetId))
                return string.Empty;

            try
            {
                var _aspnetId = new SqlParameter()
                {
                    ParameterName = "@Id",
                    SqlDbType = System.Data.SqlDbType.VarChar,
                    Direction = System.Data.ParameterDirection.Input,
                    Size = 450,
                    Value = aspnetId

                };

                var _userId = new SqlParameter()
                {
                    ParameterName = "@UserId",
                    SqlDbType = System.Data.SqlDbType.VarChar,
                    Direction = System.Data.ParameterDirection.Output,
                    Size = 10
                };

                using (SqlConnection _connection = new (Database.GetConnectionString()))
                {
                    _connection.Open();
                    using (SqlCommand _command = _connection.CreateCommand())
                    {
                        _command.CommandText = "AspNetGetUserId";
                        _command.CommandType = CommandType.StoredProcedure;
                        _command.Parameters.Add(_aspnetId);
                        _command.Parameters.Add(_userId);

                        await _command.ExecuteNonQueryAsync();
                    }
                    _connection.Close();
                }

                return _userId.Value is string userId ? userId : string.Empty;

            }
            catch (Exception e)
            {
                await ErrorLog(e);
                return string.Empty;
            }
        }

        public async Task<string> GetUserName(string aspnetId)
        {
            if (string.IsNullOrWhiteSpace(aspnetId))
                return string.Empty;

            try
            {
                var _aspnetId = new SqlParameter()
                {
                    ParameterName = "@Id",
                    SqlDbType = System.Data.SqlDbType.VarChar,
                    Direction = System.Data.ParameterDirection.Input,
                    Size = 450,
                    Value = aspnetId
                };

                var _userName = new SqlParameter()
                {
                    ParameterName = "@UserName",
                    SqlDbType = System.Data.SqlDbType.VarChar,
                    Direction = System.Data.ParameterDirection.Output,
                    Size = 50
                };

                using (SqlConnection _connection = new (Database.GetConnectionString()))
                {
                    _connection.Open();
                    using (SqlCommand _command = _connection.CreateCommand())
                    {
                        _command.CommandText = "dbo.AspNetGetUserName";
                        _command.CommandType = CommandType.StoredProcedure;
                        _command.Parameters.Add(_aspnetId);
                        _command.Parameters.Add(_userName);

                        await _command.ExecuteNonQueryAsync();
                    }
                    _connection.Close();
                }

                return _userName.Value is string userName ? userName : string.Empty;

            }
            catch (Exception e)
            {
                await ErrorLog(e);
                return string.Empty;
            }
        }

        public async Task<string> GetAspNetId(string userId)
        {
            try
            {
                var _userId = new SqlParameter()
                {
                    ParameterName = "@UserId",
                    SqlDbType = System.Data.SqlDbType.VarChar,
                    Direction = System.Data.ParameterDirection.Input,
                    Size = 10,
                    Value = userId
                };

                var _aspnetId = new SqlParameter()
                {
                    ParameterName = "@Id",
                    SqlDbType = System.Data.SqlDbType.VarChar,
                    Direction = System.Data.ParameterDirection.Output,
                    Size = 450
                };

                using (SqlConnection _connection = new (Database.GetConnectionString()))
                {
                    _connection.Open();
                    using (SqlCommand _command = _connection.CreateCommand())
                    {
                        _command.CommandText = "dbo.AspNetGetId";
                        _command.CommandType = CommandType.StoredProcedure;
                        _command.Parameters.Add(_userId);
                        _command.Parameters.Add(_aspnetId);

                        await _command.ExecuteNonQueryAsync();
                    }
                    _connection.Close();
                }

                return (string)_aspnetId.Value;

            }
            catch (Exception e)
            {
                await ErrorLog(e);
                return string.Empty;
            }
        }
        #endregion

        #region Subjects
        public async Task<bool> SubjectRebuild(string subjectCode)
        {
            try
            {
                using SqlConnection connection = new(Database.GetConnectionString());
                await connection.OpenAsync();

                using SqlCommand command = connection.CreateCommand();
                command.CommandText = "Subject.proc_Rebuild";
                command.CommandType = CommandType.StoredProcedure;
                command.Parameters.Add(new SqlParameter("@SubjectCode", SqlDbType.NVarChar, 50) { Value = subjectCode });

                var result = await command.ExecuteNonQueryAsync();
                return result != 0;
            }
            catch (Exception e)
            {
                await ErrorLog(e);
                return false;
            }
        }

        public async Task<string> SubjectAddRoot(string subjectName, short subjectTypeCode)
        {
            try
            {
                using SqlConnection connection = new(Database.GetConnectionString());
                await connection.OpenAsync();

                using SqlCommand command = connection.CreateCommand();
                command.CommandText = "Subject.proc_AddRoot";
                command.CommandType = CommandType.StoredProcedure;
                command.Parameters.Add(new SqlParameter("@SubjectName", SqlDbType.NVarChar, 100) { Value = subjectName });
                command.Parameters.Add(new SqlParameter("@SubjectTypeCode", SqlDbType.SmallInt) { Value = subjectTypeCode });

                var subjectCode = new SqlParameter("@SubjectCode", SqlDbType.NVarChar, 50) {
                    Direction = ParameterDirection.Output
                };

                command.Parameters.Add(subjectCode);

                await command.ExecuteNonQueryAsync();

                return Convert.ToString(subjectCode.Value) ?? string.Empty;
            }
            catch (Exception e)
            {
                await ErrorLog(e);
                return string.Empty;
            }
        }

        public async Task<SubjectAddParentPlan> SubjectAddParentPreview(string parentSubjectCode, string childSubjectCode)
        {
            try
            {
                using SqlConnection connection = new(Database.GetConnectionString());
                await connection.OpenAsync();

                using SqlCommand command = connection.CreateCommand();
                command.CommandText = "Subject.proc_AddParentPreview";
                command.CommandType = CommandType.StoredProcedure;
                command.Parameters.Add(new SqlParameter("@ParentSubjectCode", SqlDbType.NVarChar, 50) { Value = parentSubjectCode });
                command.Parameters.Add(new SqlParameter("@ChildSubjectCode", SqlDbType.NVarChar, 50) { Value = childSubjectCode });

                using var reader = await command.ExecuteReaderAsync();
                if (await reader.ReadAsync())
                {
                    return new SubjectAddParentPlan {
                        ActionCode = (NodeEnum.ActionCode)Convert.ToInt16(reader["ActionCode"]),
                        CanProceed = Convert.ToBoolean(reader["CanProceed"]),
                        Message = Convert.ToString(reader["Message"]) ?? string.Empty,
                        ParentSubjectCode = Convert.ToString(reader["ParentSubjectCode"]) ?? string.Empty,
                        ChildSubjectCode = Convert.ToString(reader["ChildSubjectCode"]) ?? string.Empty
                    };
                }

                return new SubjectAddParentPlan {
                    ActionCode = NodeEnum.ActionCode.Blocked,
                    CanProceed = false,
                    Message = "No add-parent preview was returned."
                };
            }
            catch (Exception e)
            {
                await ErrorLog(e);
                return new SubjectAddParentPlan {
                    ActionCode = NodeEnum.ActionCode.Blocked,
                    CanProceed = false,
                    Message = "Unable to evaluate namespace addition."
                };
            }
        }

        public async Task<SubjectAddParentPlan> SubjectAddParent(string parentSubjectCode, string childSubjectCode)
        {
            try
            {
                using SqlConnection connection = new(Database.GetConnectionString());
                await connection.OpenAsync();

                using SqlCommand command = connection.CreateCommand();
                command.CommandText = "Subject.proc_AddParent";
                command.CommandType = CommandType.StoredProcedure;
                command.Parameters.Add(new SqlParameter("@ParentSubjectCode", SqlDbType.NVarChar, 50) { Value = parentSubjectCode });
                command.Parameters.Add(new SqlParameter("@ChildSubjectCode", SqlDbType.NVarChar, 50) { Value = childSubjectCode });

                using var reader = await command.ExecuteReaderAsync();
                if (await reader.ReadAsync())
                {
                    return new SubjectAddParentPlan {
                        ActionCode = (NodeEnum.ActionCode)Convert.ToInt16(reader["ActionCode"]),
                        CanProceed = Convert.ToBoolean(reader["CanProceed"]),
                        Message = Convert.ToString(reader["Message"]) ?? string.Empty,
                        ParentSubjectCode = Convert.ToString(reader["ParentSubjectCode"]) ?? string.Empty,
                        ChildSubjectCode = Convert.ToString(reader["ChildSubjectCode"]) ?? string.Empty
                    };
                }

                return new SubjectAddParentPlan {
                    ActionCode = NodeEnum.ActionCode.Blocked,
                    CanProceed = false,
                    Message = "No add-parent result was returned."
                };
            }
            catch (Exception e)
            {
                await ErrorLog(e);
                return new SubjectAddParentPlan {
                    ActionCode = NodeEnum.ActionCode.Blocked,
                    CanProceed = false,
                    Message = "Unable to add the namespace relationship."
                };
            }
        }

        public async Task<SubjectRemovalPlan> SubjectRemoveNamespacePreview(string parentSubjectCode, string childSubjectCode)
        {
            try
            {
                using SqlConnection connection = new(Database.GetConnectionString());
                await connection.OpenAsync();

                using SqlCommand command = connection.CreateCommand();
                command.CommandText = "Subject.proc_RemoveNamespacePreview";
                command.CommandType = CommandType.StoredProcedure;
                command.Parameters.Add(new SqlParameter("@ParentSubjectCode", SqlDbType.NVarChar, 50) { Value = parentSubjectCode });
                command.Parameters.Add(new SqlParameter("@ChildSubjectCode", SqlDbType.NVarChar, 50) { Value = childSubjectCode });

                using var reader = await command.ExecuteReaderAsync();
                if (await reader.ReadAsync())
                {
                    return ReadSubjectRemovalPlan(reader);
                }

                return new SubjectRemovalPlan {
                    ActionCode = NodeEnum.ActionCode.Blocked,
                    CanProceed = false,
                    Message = "No removal preview was returned."
                };
            }
            catch (Exception e)
            {
                await ErrorLog(e);
                return new SubjectRemovalPlan {
                    ActionCode = NodeEnum.ActionCode.Blocked,
                    CanProceed = false,
                    Message = "Unable to evaluate namespace removal."
                };
            }
        }

        public async Task<SubjectRemovalPlan> SubjectRemoveNamespace(string parentSubjectCode, string childSubjectCode)
        {
            try
            {
                using SqlConnection connection = new(Database.GetConnectionString());
                await connection.OpenAsync();

                using SqlCommand command = connection.CreateCommand();
                command.CommandText = "Subject.proc_RemoveNamespace";
                command.CommandType = CommandType.StoredProcedure;
                command.Parameters.Add(new SqlParameter("@ParentSubjectCode", SqlDbType.NVarChar, 50) { Value = parentSubjectCode });
                command.Parameters.Add(new SqlParameter("@ChildSubjectCode", SqlDbType.NVarChar, 50) { Value = childSubjectCode });

                using var reader = await command.ExecuteReaderAsync();
                if (await reader.ReadAsync())
                {
                    return ReadSubjectRemovalPlan(reader);
                }

                return new SubjectRemovalPlan {
                    ActionCode = NodeEnum.ActionCode.Blocked,
                    CanProceed = false,
                    Message = "No namespace removal result was returned."
                };
            }
            catch (Exception e)
            {
                await ErrorLog(e);
                return new SubjectRemovalPlan {
                    ActionCode = NodeEnum.ActionCode.Blocked,
                    CanProceed = false,
                    Message = "Unable to remove the namespace relationship."
                };
            }
        }

        private static SubjectRemovalPlan ReadSubjectRemovalPlan(SqlDataReader reader)
        {
            return new SubjectRemovalPlan {
                ActionCode = (NodeEnum.ActionCode)Convert.ToInt16(reader["ActionCode"]),
                CanProceed = Convert.ToBoolean(reader["CanProceed"]),
                Message = Convert.ToString(reader["Message"]) ?? string.Empty,
                HasOtherParents = Convert.ToBoolean(reader["HasOtherParents"]),
                AffectedSubjectCount = Convert.ToInt32(reader["AffectedSubjectCount"]),
                InvoiceCount = Convert.ToInt32(reader["InvoiceCount"]),
                PaymentCount = Convert.ToInt32(reader["PaymentCount"]),
                ProjectCount = Convert.ToInt32(reader["ProjectCount"])
            };
        }

        public async Task<SubjectReparentPlan> SubjectReparentPreview(string oldParentSubjectCode, string childSubjectCode, string newParentSubjectCode)
        {
            try
            {
                using SqlConnection connection = new(Database.GetConnectionString());
                await connection.OpenAsync();

                using SqlCommand command = connection.CreateCommand();
                command.CommandText = "Subject.proc_ReparentPreview";
                command.CommandType = CommandType.StoredProcedure;
                command.Parameters.Add(new SqlParameter("@OldParentSubjectCode", SqlDbType.NVarChar, 50) { Value = oldParentSubjectCode });
                command.Parameters.Add(new SqlParameter("@ChildSubjectCode", SqlDbType.NVarChar, 50) { Value = childSubjectCode });
                command.Parameters.Add(new SqlParameter("@NewParentSubjectCode", SqlDbType.NVarChar, 50) { Value = newParentSubjectCode });

                using var reader = await command.ExecuteReaderAsync();
                if (await reader.ReadAsync())
                {
                    return ReadSubjectReparentPlan(reader);
                }

                return new SubjectReparentPlan {
                    ActionCode = NodeEnum.ActionCode.Blocked,
                    CanProceed = false,
                    Message = "No move preview was returned."
                };
            }
            catch (Exception e)
            {
                await ErrorLog(e);
                return new SubjectReparentPlan {
                    ActionCode = NodeEnum.ActionCode.Blocked,
                    CanProceed = false,
                    Message = "Unable to evaluate move."
                };
            }
        }

        public async Task<SubjectReparentPlan> SubjectReparent(string oldParentSubjectCode, string childSubjectCode, string newParentSubjectCode)
        {
            try
            {
                using SqlConnection connection = new(Database.GetConnectionString());
                await connection.OpenAsync();

                using SqlCommand command = connection.CreateCommand();
                command.CommandText = "Subject.proc_Reparent";
                command.CommandType = CommandType.StoredProcedure;
                command.Parameters.Add(new SqlParameter("@OldParentSubjectCode", SqlDbType.NVarChar, 50) { Value = oldParentSubjectCode });
                command.Parameters.Add(new SqlParameter("@ChildSubjectCode", SqlDbType.NVarChar, 50) { Value = childSubjectCode });
                command.Parameters.Add(new SqlParameter("@NewParentSubjectCode", SqlDbType.NVarChar, 50) { Value = newParentSubjectCode });

                using var reader = await command.ExecuteReaderAsync();
                if (await reader.ReadAsync())
                {
                    return ReadSubjectReparentPlan(reader);
                }

                return new SubjectReparentPlan {
                    ActionCode = NodeEnum.ActionCode.Blocked,
                    CanProceed = false,
                    Message = "No move result was returned."
                };
            }
            catch (Exception e)
            {
                await ErrorLog(e);
                return new SubjectReparentPlan {
                    ActionCode = NodeEnum.ActionCode.Blocked,
                    CanProceed = false,
                    Message = "Unable to move the namespace relationship."
                };
            }
        }

        private static SubjectReparentPlan ReadSubjectReparentPlan(SqlDataReader reader)
        {
            return new SubjectReparentPlan {
                ActionCode = (NodeEnum.ActionCode)Convert.ToInt16(reader["ActionCode"]),
                CanProceed = Convert.ToBoolean(reader["CanProceed"]),
                Message = Convert.ToString(reader["Message"]) ?? string.Empty,
                OldParentSubjectCode = Convert.ToString(reader["OldParentSubjectCode"]) ?? string.Empty,
                NewParentSubjectCode = Convert.ToString(reader["NewParentSubjectCode"]) ?? string.Empty,
                ChildSubjectCode = Convert.ToString(reader["ChildSubjectCode"]) ?? string.Empty
            };
        }

        public async Task<string> NextAddressCode(string accountCode)
        {
            try
            {
                var _accountCode = new SqlParameter()
                {
                    ParameterName = "@SubjectCode",
                    SqlDbType = System.Data.SqlDbType.VarChar,
                    Direction = System.Data.ParameterDirection.Input,
                    Size = 10,
                    Value = accountCode
                };

                var _addressCode = new SqlParameter()
                {
                    ParameterName = "@AddressCode",
                    SqlDbType = System.Data.SqlDbType.VarChar,
                    Direction = System.Data.ParameterDirection.Output,
                    Size = 15
                };
                using (SqlConnection _connection = new (Database.GetConnectionString()))
                {
                    _connection.Open();
                    using (SqlCommand _command = _connection.CreateCommand())
                    {
                        _command.CommandText = "Subject.proc_NextAddressCode";
                        _command.CommandType = CommandType.StoredProcedure;
                        _command.Parameters.Add(_accountCode);
                        _command.Parameters.Add(_addressCode);

                        await _command.ExecuteNonQueryAsync();
                    }
                    _connection.Close();
                }

                return (string)_addressCode.Value;
            }
            catch (Exception e)
            {
                await ErrorLog(e);
                return string.Empty;
            }
        }

        public async Task<string> SubjectSubjectCodeDefault(string accountName)
        {
            try
            {
                var _accountName = new SqlParameter()
                {
                    ParameterName = "@SubjectName",
                    SqlDbType = System.Data.SqlDbType.VarChar,
                    Direction = System.Data.ParameterDirection.Input,
                    Size = 255,
                    Value = accountName
                };

                var _accountCode = new SqlParameter()
                {
                    ParameterName = "@SubjectCode",
                    SqlDbType = System.Data.SqlDbType.VarChar,
                    Direction = System.Data.ParameterDirection.Output,
                    Size = 10
                };
                using (SqlConnection _connection = new (Database.GetConnectionString()))
                {
                    _connection.Open();
                    using (SqlCommand _command = _connection.CreateCommand())
                    {
                        _command.CommandText = "Subject.proc_DefaultSubjectCode";
                        _command.CommandType = CommandType.StoredProcedure;
                        _command.Parameters.Add(_accountName);
                        _command.Parameters.Add(_accountCode);

                        await _command.ExecuteNonQueryAsync();
                    }
                    _connection.Close();
                }

                return (string)_accountCode.Value;
            }
            catch (Exception e)
            {
                await ErrorLog(e);
                return string.Empty;
            }
        }

        public async Task<string> SubjectTaxCodeDefault(string accountCode)
        {
            try
            {
                var _accountCode = new SqlParameter()
                {
                    ParameterName = "@SubjectCode",
                    SqlDbType = System.Data.SqlDbType.VarChar,
                    Direction = System.Data.ParameterDirection.Input,
                    Size = 10,
                    Value = accountCode
                };

                var _taxCode = new SqlParameter()
                {
                    ParameterName = "@TaxCode",
                    SqlDbType = System.Data.SqlDbType.VarChar,
                    Direction = System.Data.ParameterDirection.Output,
                    Size = 10
                };
                using (SqlConnection _connection = new (Database.GetConnectionString()))
                {
                    _connection.Open();
                    using (SqlCommand _command = _connection.CreateCommand())
                    {
                        _command.CommandText = "Subject.proc_DefaultTaxCode";
                        _command.CommandType = CommandType.StoredProcedure;
                        _command.Parameters.Add(_accountCode);
                        _command.Parameters.Add(_taxCode);

                        await _command.ExecuteNonQueryAsync();
                    }
                    _connection.Close();
                }

                return (string)_taxCode.Value;
            }
            catch (Exception e)
            {
                await ErrorLog(e);
                return string.Empty;
            }
        }

        public async Task<string> SubjectEmailAddressDefault(string accountCode)
        {
            try
            {
                var _accountCode = new SqlParameter()
                {
                    ParameterName = "@SubjectCode",
                    SqlDbType = System.Data.SqlDbType.VarChar,
                    Direction = System.Data.ParameterDirection.Input,
                    Size = 10,
                    Value = accountCode
                };

                var _emailAddress = new SqlParameter()
                {
                    ParameterName = "@EmailAddress",
                    SqlDbType = System.Data.SqlDbType.VarChar,
                    Direction = System.Data.ParameterDirection.Output,
                    Size = 255
                };

                using (SqlConnection _connection = new (Database.GetConnectionString()))
                {
                    _connection.Open();
                    using (SqlCommand _command = _connection.CreateCommand())
                    {
                        _command.CommandText = "Subject.proc_DefaultEmailAddress";
                        _command.CommandType = CommandType.StoredProcedure;
                        _command.Parameters.Add(_accountCode);
                        _command.Parameters.Add(_emailAddress);

                        await _command.ExecuteNonQueryAsync();
                    }
                    _connection.Close();
                }

                return (string)_emailAddress.Value;
            }
            catch (Exception e)
            {
                await ErrorLog(e);
                return string.Empty;
            }
        }

        public async Task<decimal> Subject_BalanceOutstanding(string subjectCode, string? parentSubjectCode = null)
        {
            try
            {
                var _accountCode = new SqlParameter() {
                    ParameterName = "@SubjectCode",
                    SqlDbType = System.Data.SqlDbType.VarChar,
                    Direction = System.Data.ParameterDirection.Input,
                    Size = 50,
                    Value = subjectCode
                };

                var _balance = new SqlParameter() {
                    ParameterName = "@Balance",
                    SqlDbType = System.Data.SqlDbType.Decimal,
                    Size = 18,
                    Precision = 5,
                    Direction = System.Data.ParameterDirection.Output
                };

                var _parentSubjectCode = new SqlParameter() {
                    ParameterName = "@ParentSubjectCode",
                    SqlDbType = System.Data.SqlDbType.VarChar,
                    Direction = System.Data.ParameterDirection.Input,
                    Size = 50,
                    Value = string.IsNullOrWhiteSpace(parentSubjectCode)
                        ? DBNull.Value
                        : parentSubjectCode.Trim()
                };

                using (SqlConnection _connection = new(Database.GetConnectionString()))
                {
                    _connection.Open();
                    using (SqlCommand _command = _connection.CreateCommand())
                    {
                        _command.CommandText = "Subject.proc_BalanceOutstanding";
                        _command.CommandType = CommandType.StoredProcedure;
                        _command.Parameters.Add(_accountCode);
                        _command.Parameters.Add(_balance);
                        _command.Parameters.Add(_parentSubjectCode);

                        await _command.ExecuteNonQueryAsync();
                    }
                    _connection.Close();
                }

                return (decimal)_balance.Value;
            }
            catch (Exception e)
            {
                await ErrorLog(e);
                return 0;
            }
        }

        public async Task<decimal> BalanceToPay(string accountCode)
        {
            try
            {
                var _accountCode = new SqlParameter()
                {
                    ParameterName = "@SubjectCode",
                    SqlDbType = System.Data.SqlDbType.VarChar,
                    Direction = System.Data.ParameterDirection.Input,
                    Size = 10,
                    Value = accountCode
                };

                var _balance = new SqlParameter()
                {
                    ParameterName = "@Balance",
                    SqlDbType = System.Data.SqlDbType.Decimal,
                    Size = 18,
                    Precision = 5,
                    Direction = System.Data.ParameterDirection.Output
                };

                using (SqlConnection _connection = new (Database.GetConnectionString()))
                {
                    _connection.Open();
                    using (SqlCommand _command = _connection.CreateCommand())
                    {
                        _command.CommandText = "Subject.proc_BalanceToPay";
                        _command.CommandType = CommandType.StoredProcedure;
                        _command.Parameters.Add(_accountCode);
                        _command.Parameters.Add(_balance);

                        await _command.ExecuteNonQueryAsync();
                    }
                    _connection.Close();
                }

                return (decimal)_balance.Value;
            }
            catch (Exception e)
            {
                await ErrorLog(e);
                return 0;
            }
        }

        #endregion

        #region Activities
        public async Task<string> ParentObject(string activityCode)
        {
            try
            {
                var _activityCode = new SqlParameter()
                {
                    ParameterName = "@ObjectCode",
                    SqlDbType = System.Data.SqlDbType.VarChar,
                    Direction = System.Data.ParameterDirection.Input,
                    Size = 50,
                    Value = activityCode
                };

                var _parentCode = new SqlParameter()
                {
                    ParameterName = "@ParentCode",
                    SqlDbType = System.Data.SqlDbType.VarChar,
                    Direction = System.Data.ParameterDirection.Output,
                    Size = 50
                };

                using (SqlConnection _connection = new (Database.GetConnectionString()))
                {
                    _connection.Open();
                    using (SqlCommand _command = _connection.CreateCommand())
                    {
                        _command.CommandText = "Object.proc_Parent";
                        _command.CommandType = CommandType.StoredProcedure;
                        _command.Parameters.Add(_activityCode);
                        _command.Parameters.Add(_parentCode);

                        await _command.ExecuteNonQueryAsync();
                    }
                    _connection.Close();
                }

                return (string)_parentCode.Value;
            }
            catch (Exception e)
            {
                await ErrorLog(e);
                return string.Empty;
            }
        }

        public async Task<short> GetObjectStepNumber(string activityCode)
        {
            try
            {
                var _activityCode = new SqlParameter()
                {
                    ParameterName = "@ObjectCode",
                    SqlDbType = System.Data.SqlDbType.VarChar,
                    Direction = System.Data.ParameterDirection.Input,
                    Size = 50,
                    Value = activityCode
                };

                var _stepNumber = new SqlParameter()
                {
                    ParameterName = "@StepNumber",
                    SqlDbType = System.Data.SqlDbType.SmallInt,
                    Direction = System.Data.ParameterDirection.Output
                };

                using (SqlConnection _connection = new (Database.GetConnectionString()))
                {
                    _connection.Open();
                    using (SqlCommand _command = _connection.CreateCommand())
                    {
                        _command.CommandText = "Object.proc_NextStepNumber";
                        _command.CommandType = CommandType.StoredProcedure;
                        _command.Parameters.Add(_activityCode);
                        _command.Parameters.Add(_stepNumber);

                        await _command.ExecuteNonQueryAsync();
                    }
                    _connection.Close();
                }

                return (short)_stepNumber.Value;

            }
            catch (Exception e)
            {
                await ErrorLog(e);
                return (short)10;
            }
        }

        public async Task<short> GetObjectAtttributeOrder(string activityCode)
        {
            try
            {
                var _activityCode = new SqlParameter()
                {
                    ParameterName = "@ObjectCode",
                    SqlDbType = System.Data.SqlDbType.VarChar,
                    Direction = System.Data.ParameterDirection.Input,
                    Size = 50,
                    Value = activityCode
                };

                var _printOrder = new SqlParameter()
                {
                    ParameterName = "@PrintOrder",
                    SqlDbType = System.Data.SqlDbType.SmallInt,
                    Direction = System.Data.ParameterDirection.Output
                };

                using (SqlConnection _connection = new (Database.GetConnectionString()))
                {
                    _connection.Open();
                    using (SqlCommand _command = _connection.CreateCommand())
                    {
                        _command.CommandText = "Object.proc_NextAttributeOrder";
                        _command.CommandType = CommandType.StoredProcedure;
                        _command.Parameters.Add(_activityCode);
                        _command.Parameters.Add(_printOrder);

                        await _command.ExecuteNonQueryAsync();
                    }
                    _connection.Close();
                }

                return (short)_printOrder.Value;

            }
            catch (Exception e)
            {
                await ErrorLog(e);
                return (short)10;
            }
        }

        public async Task<short> GetObjectOperationNumber(string activityCode)
        {
            try
            {
                var _activityCode = new SqlParameter()
                {
                    ParameterName = "@ObjectCode",
                    SqlDbType = System.Data.SqlDbType.VarChar,
                    Direction = System.Data.ParameterDirection.Input,
                    Size = 50,
                    Value = activityCode
                };

                var _operationNumber = new SqlParameter()
                {
                    ParameterName = "@OperationNumber",
                    SqlDbType = System.Data.SqlDbType.SmallInt,
                    Direction = System.Data.ParameterDirection.Output
                };

                using (SqlConnection _connection = new (Database.GetConnectionString()))
                {
                    _connection.Open();
                    using (SqlCommand _command = _connection.CreateCommand())
                    {
                        _command.CommandText = "Object.proc_NextOperationNumber";
                        _command.CommandType = CommandType.StoredProcedure;
                        _command.Parameters.Add(_activityCode);
                        _command.Parameters.Add(_operationNumber);

                        await _command.ExecuteNonQueryAsync();
                    }
                    _connection.Close();
                }

                return (short)_operationNumber.Value;

            }
            catch (Exception e)
            {
                await ErrorLog(e);
                return (short)10;
            }
        }
        #endregion

        #region Invoice
        public async Task<string> InvoiceRaise(string projectCode, NodeEnum.InvoiceType invoiceType, DateTime invoicedOn)
        {
            try
            {
                var _projectCode = new SqlParameter()
                {
                    ParameterName = "@ProjectCode",
                    SqlDbType = System.Data.SqlDbType.VarChar,
                    Direction = System.Data.ParameterDirection.Input,
                    Size = 20,
                    Value = projectCode
                };

                var _invoiceType = new SqlParameter()
                {
                    ParameterName = "@InvoiceTypeCode",
                    SqlDbType = System.Data.SqlDbType.SmallInt,
                    Direction = System.Data.ParameterDirection.Input,
                    Value = (short)invoiceType
                };

                var _invoicedOn = new SqlParameter()
                {
                    ParameterName = "@InvoicedOn",
                    SqlDbType = System.Data.SqlDbType.SmallInt,
                    Direction = System.Data.ParameterDirection.Input,
                    Value = invoicedOn.Date
                };

                var _invoiceNumber = new SqlParameter()
                {
                    ParameterName = "@InvoiceNumber",
                    SqlDbType = System.Data.SqlDbType.VarChar,
                    Direction = System.Data.ParameterDirection.Output,
                    Size = 20
                };

                using (SqlConnection _connection = new (Database.GetConnectionString()))
                {
                    _connection.Open();
                    using (SqlCommand _command = _connection.CreateCommand())
                    {
                        _command.CommandText = "Invoice.proc_Raise";
                        _command.CommandType = CommandType.StoredProcedure;
                        _command.Parameters.Add(_projectCode);
                        _command.Parameters.Add(_invoiceType);
                        _command.Parameters.Add(_invoicedOn);
                        _command.Parameters.Add(_invoiceNumber);

                        await _command.ExecuteNonQueryAsync();
                    }
                    _connection.Close();
                }

                return (string)_invoiceNumber.Value;
            }
            catch (Exception e)
            {
                await ErrorLog(e);
                return string.Empty;
            }
        }

        public async Task<string> InvoiceRaiseBlank(string subjectCode, NodeEnum.InvoiceType invoiceType, string? parentSubjectCode = null)
        {
            try
            {
                var _subjectCode = new SqlParameter() {
                    ParameterName = "@SubjectCode",
                    SqlDbType = SqlDbType.VarChar,
                    Direction = ParameterDirection.Input,
                    Size = 50,
                    Value = subjectCode
                };

                var _invoiceType = new SqlParameter() {
                    ParameterName = "@InvoiceTypeCode",
                    SqlDbType = SqlDbType.SmallInt,
                    Direction = ParameterDirection.Input,
                    Value = (short)invoiceType
                };

                var _invoiceNumber = new SqlParameter() {
                    ParameterName = "@InvoiceNumber",
                    SqlDbType = SqlDbType.VarChar,
                    Direction = ParameterDirection.Output,
                    Size = 20
                };

                var _parentSubjectCode = new SqlParameter() {
                    ParameterName = "@ParentSubjectCode",
                    SqlDbType = SqlDbType.VarChar,
                    Direction = ParameterDirection.Input,
                    Size = 50,
                    Value = string.IsNullOrWhiteSpace(parentSubjectCode)
                        ? DBNull.Value
                        : parentSubjectCode.Trim()
                };

                using (SqlConnection _connection = new(Database.GetConnectionString()))
                {
                    _connection.Open();
                    using (SqlCommand _command = _connection.CreateCommand())
                    {
                        _command.CommandText = "Invoice.proc_RaiseBlank";
                        _command.CommandType = CommandType.StoredProcedure;
                        _command.Parameters.Add(_subjectCode);
                        _command.Parameters.Add(_invoiceType);
                        _command.Parameters.Add(_invoiceNumber);
                        _command.Parameters.Add(_parentSubjectCode);

                        await _command.ExecuteNonQueryAsync();
                    }
                    _connection.Close();
                }

                return (string)_invoiceNumber.Value;
            }
            catch (Exception e)
            {
                await ErrorLog(e);
                return string.Empty;
            }
        }

        public async Task<string> InvoiceCredit(string invoiceNumber)
        {
            try
            {
                var _invoiceNumber = new SqlParameter()
                {
                    ParameterName = "@InvoiceNumber",
                    SqlDbType = System.Data.SqlDbType.VarChar,
                    Direction = System.Data.ParameterDirection.InputOutput,
                    Size = 20,
                    Value = invoiceNumber
                };

                using (SqlConnection _connection = new (Database.GetConnectionString()))
                {
                    _connection.Open();
                    using (SqlCommand _command = _connection.CreateCommand())
                    {
                        _command.CommandText = "Invoice.proc_Credit";
                        _command.CommandType = CommandType.StoredProcedure;
                        _command.Parameters.Add(_invoiceNumber);

                        await _command.ExecuteNonQueryAsync();
                    }
                    _connection.Close();
                }

                return (string)_invoiceNumber.Value;
            }
            catch (Exception e)
            {
                await ErrorLog(e);
                return string.Empty;
            }
        }

        public async Task<string> InvoicePay(string invoiceNumber, DateTime paidOn, bool postPayment)
        {
            try
            {
                var _invoiceNumber = new SqlParameter()
                {
                    ParameterName = "@InvoiceNumber",
                    SqlDbType = System.Data.SqlDbType.VarChar,
                    Direction = System.Data.ParameterDirection.Input,
                    Size = 20,
                    Value = invoiceNumber
                };

                var _paidOn = new SqlParameter()
                {
                    ParameterName = "@PaidOn",
                    SqlDbType = System.Data.SqlDbType.SmallInt,
                    Direction = System.Data.ParameterDirection.Input,
                    Value = paidOn.Date
                };

                var _postPayment = new SqlParameter()
                {
                    ParameterName = "@Post",
                    SqlDbType = System.Data.SqlDbType.Bit,
                    Direction = System.Data.ParameterDirection.Input,
                    Value = postPayment
                };

                var _paymentCode = new SqlParameter()
                {
                    ParameterName = "@PaymentCode",
                    SqlDbType = System.Data.SqlDbType.VarChar,
                    Direction = System.Data.ParameterDirection.Output,
                    Size = 20
                };

                using (SqlConnection _connection = new (Database.GetConnectionString()))
                {
                    _connection.Open();
                    using (SqlCommand _command = _connection.CreateCommand())
                    {
                        _command.CommandText = "Invoice.proc_Pay";
                        _command.CommandType = CommandType.StoredProcedure;
                        _command.Parameters.Add(_invoiceNumber);
                        _command.Parameters.Add(_paidOn);
                        _command.Parameters.Add(_postPayment);
                        _command.Parameters.Add(_paymentCode);

                        await _command.ExecuteNonQueryAsync();
                    }
                    _connection.Close();
                }

                return (string)_paymentCode.Value;
            }
            catch (Exception e)
            {
                await ErrorLog(e);
                return string.Empty;
            }
        }

        public async Task<NodeEnum.DocType> InvoiceDefaultDocType(string invoiceNumber)
        {
            try
            {
                var _invoiceNumber = new SqlParameter()
                {
                    ParameterName = "@InvoiceNumber",
                    SqlDbType = System.Data.SqlDbType.VarChar,
                    Direction = System.Data.ParameterDirection.Input,
                    Size = 20,
                    Value = invoiceNumber
                };

                var _docType = new SqlParameter()
                {
                    ParameterName = "@DocTypeCode",
                    SqlDbType = System.Data.SqlDbType.SmallInt,
                    Direction = System.Data.ParameterDirection.Output
                };

                using (SqlConnection _connection = new (Database.GetConnectionString()))
                {
                    _connection.Open();
                    using (SqlCommand _command = _connection.CreateCommand())
                    {
                        _command.CommandText = "Invoice.proc_Pay";
                        _command.CommandType = CommandType.StoredProcedure;
                        _command.Parameters.Add(_invoiceNumber);
                        _command.Parameters.Add(_docType);

                        await _command.ExecuteNonQueryAsync();
                    }
                    _connection.Close();
                }

                return (NodeEnum.DocType)_docType.Value;
            }
            catch (Exception e)
            {
                await ErrorLog(e);
                return NodeEnum.DocType.SalesInvoice;
            }
        }

        public async Task<DateTime> InvoiceDefaultPaymentOn(string accountCode, DateTime actionOn)
        {
            try
            {
                var _accountCode = new SqlParameter()
                {
                    ParameterName = "@SubjectCode",
                    SqlDbType = System.Data.SqlDbType.VarChar,
                    Direction = System.Data.ParameterDirection.Input,
                    Size = 10,
                    Value = accountCode
                };

                var _actionOn = new SqlParameter()
                {
                    ParameterName = "@ActionOn",
                    SqlDbType = System.Data.SqlDbType.DateTime,
                    Direction = System.Data.ParameterDirection.Input,
                    Value = actionOn.Date
                };

                var _paymentOn = new SqlParameter()
                {
                    ParameterName = "@PaymentOn",
                    SqlDbType = System.Data.SqlDbType.DateTime,
                    Direction = System.Data.ParameterDirection.Output
                };

                using (SqlConnection _connection = new (Database.GetConnectionString()))
                {
                    _connection.Open();
                    using (SqlCommand _command = _connection.CreateCommand())
                    {
                        _command.CommandText = "Invoice.proc_DefaultPaymentOn";
                        _command.CommandType = CommandType.StoredProcedure;
                        _command.Parameters.Add(_accountCode);
                        _command.Parameters.Add(_actionOn);
                        _command.Parameters.Add(_paymentOn);

                        await _command.ExecuteNonQueryAsync();
                    }
                    _connection.Close();
                }

                return (DateTime)_paymentOn.Value;
            }
            catch (Exception e)
            {
                await ErrorLog(e);
                return actionOn;
            }
        }

        public async Task<string> InvoiceMirror(string contractAddress)
        {
            try
            {
                var _contractAddress = new SqlParameter()
                {
                    ParameterName = "@ContractAddress",
                    SqlDbType = System.Data.SqlDbType.VarChar,
                    Direction = System.Data.ParameterDirection.Input,
                    Size = 42,
                    Value = contractAddress
                };


                var _invoiceNumber = new SqlParameter()
                {
                    ParameterName = "@InvoiceNumber",
                    SqlDbType = System.Data.SqlDbType.VarChar,
                    Direction = System.Data.ParameterDirection.Output,
                    Size = 20
                };

                using (SqlConnection _connection = new (Database.GetConnectionString()))
                {
                    _connection.Open();
                    using (SqlCommand _command = _connection.CreateCommand())
                    {
                        _command.CommandText = "Invoice.proc_Mirror";
                        _command.CommandType = CommandType.StoredProcedure;
                        _command.Parameters.Add(_contractAddress);
                        _command.Parameters.Add(_invoiceNumber);

                        await _command.ExecuteNonQueryAsync();
                    }
                    _connection.Close();
                }

                return (string)_invoiceNumber.Value;
            }
            catch (Exception e)
            {
                await ErrorLog(e);
                return string.Empty;
            }
        }
        #endregion

        #region Periods
        public async Task<short> GetYearFromPeriod(DateTime startOn)
        {
            try
            {
                var _startOn = new SqlParameter()
                {
                    ParameterName = "@StartOn",
                    SqlDbType = System.Data.SqlDbType.DateTime,
                    Direction = System.Data.ParameterDirection.Input,
                    Value = startOn
                };


                var _yearNumber = new SqlParameter()
                {
                    ParameterName = "@YearNumber",
                    SqlDbType = System.Data.SqlDbType.SmallInt,
                    Direction = System.Data.ParameterDirection.Output
                };

                using (SqlConnection _connection = new (Database.GetConnectionString()))
                {
                    _connection.Open();
                    using (SqlCommand _command = _connection.CreateCommand())
                    {
                        _command.CommandText = "App.proc_PeriodGetYear";
                        _command.CommandType = CommandType.StoredProcedure;
                        _command.Parameters.Add(_startOn);
                        _command.Parameters.Add(_yearNumber);

                        await _command.ExecuteNonQueryAsync();
                    }
                    _connection.Close();
                }

                return (short)_yearNumber.Value;
            }
            catch (Exception e)
            {
                await ErrorLog(e);
                return 0;
            }
        }

        public async Task<DateTime> AdjustToCalendar(DateTime sourceDate, short offsetDays)
        {
            try
            {
                var _sourceDate = new SqlParameter()
                {
                    ParameterName = "@SourceDate",
                    SqlDbType = System.Data.SqlDbType.DateTime,
                    Direction = System.Data.ParameterDirection.Input,
                    Value = sourceDate
                };

                var _offsetDays = new SqlParameter()
                {
                    ParameterName = "@OffsetDays",
                    SqlDbType = System.Data.SqlDbType.SmallInt,
                    Direction = System.Data.ParameterDirection.Input,
                    Value = offsetDays
                };

                var _outputDate = new SqlParameter()
                {
                    ParameterName = "@OutputDate",
                    SqlDbType = System.Data.SqlDbType.DateTime,
                    Direction = System.Data.ParameterDirection.Output
                };

                using (SqlConnection _connection = new (Database.GetConnectionString()))
                {
                    _connection.Open();
                    using (SqlCommand _command = _connection.CreateCommand())
                    {
                        _command.CommandText = "App.proc_PeriodGetYear";
                        _command.CommandType = CommandType.StoredProcedure;
                        _command.Parameters.Add(_sourceDate);
                        _command.Parameters.Add(_offsetDays);
                        _command.Parameters.Add(_outputDate);

                        await _command.ExecuteNonQueryAsync();
                    }
                    _connection.Close();
                }

                return (DateTime)_outputDate.Value;

            }
            catch (Exception e)
            {
                await ErrorLog(e);
                return sourceDate;
            }
        }
        #endregion

        #region Tasks
        public async Task<bool> IsProject(string projectCode)
        {
            try
            {
                var _projectCode = new SqlParameter()
                {
                    ParameterName = "@ProjectCode",
                    SqlDbType = System.Data.SqlDbType.VarChar,
                    Direction = System.Data.ParameterDirection.Input,
                    Size = 20,
                    Value = projectCode
                };


                var _isProject = new SqlParameter()
                {
                    ParameterName = "@IsProject",
                    SqlDbType = System.Data.SqlDbType.Bit,
                    Direction = System.Data.ParameterDirection.Output
                };

                using (SqlConnection _connection = new (Database.GetConnectionString()))
                {
                    _connection.Open();
                    using (SqlCommand _command = _connection.CreateCommand())
                    {
                        _command.CommandText = "Project.proc_IsProjected";
                        _command.CommandType = CommandType.StoredProcedure;
                        _command.Parameters.Add(_projectCode);
                        _command.Parameters.Add(_isProject);

                        await _command.ExecuteNonQueryAsync();
                    }
                    _connection.Close();
                }

                return (bool)_isProject.Value;

            }
            catch (Exception e)
            {
                await ErrorLog(e);
                return false;
            }

        }

        public async Task<bool> IsProjectFullyInvoiced(string projectCode)
        {
            try
            {
                var _projectCode = new SqlParameter()
                {
                    ParameterName = "@ProjectCode",
                    SqlDbType = System.Data.SqlDbType.VarChar,
                    Direction = System.Data.ParameterDirection.Input,
                    Size = 20,
                    Value = projectCode
                };


                var _isFullyInvoiced = new SqlParameter()
                {
                    ParameterName = "@FullyInvoiced",
                    SqlDbType = System.Data.SqlDbType.Bit,
                    Direction = System.Data.ParameterDirection.Output
                };

                using (SqlConnection _connection = new (Database.GetConnectionString()))
                {
                    _connection.Open();
                    using (SqlCommand _command = _connection.CreateCommand())
                    {
                        _command.CommandText = "Project.proc_FullyInvoiced";
                        _command.CommandType = CommandType.StoredProcedure;
                        _command.Parameters.Add(_projectCode);
                        _command.Parameters.Add(_isFullyInvoiced);

                        await _command.ExecuteNonQueryAsync();
                    }
                    _connection.Close();
                }

                return (bool)_isFullyInvoiced.Value;

            }
            catch (Exception e)
            {
                await ErrorLog(e);
                return false;
            }
        }

        public async Task<string> ParentProjectCode(string projectCode)
        {
            try
            {
                var _projectCode = new SqlParameter()
                {
                    ParameterName = "@ProjectCode",
                    SqlDbType = System.Data.SqlDbType.VarChar,
                    Direction = System.Data.ParameterDirection.Input,
                    Size = 20,
                    Value = projectCode
                };


                var _parentProjectCode = new SqlParameter()
                {
                    ParameterName = "@ParentProjectCode",
                    SqlDbType = System.Data.SqlDbType.VarChar,
                    Size = 20,
                    Direction = System.Data.ParameterDirection.Output
                };

                using (SqlConnection _connection = new (Database.GetConnectionString()))
                {
                    _connection.Open();
                    using (SqlCommand _command = _connection.CreateCommand())
                    {
                        _command.CommandText = "Project.proc_Parent";
                        _command.CommandType = CommandType.StoredProcedure;
                        _command.Parameters.Add(_projectCode);
                        _command.Parameters.Add(_parentProjectCode);

                        await _command.ExecuteNonQueryAsync();
                    }
                    _connection.Close();
                }

                return (string)_parentProjectCode.Value;

            }
            catch (Exception e)
            {
                await ErrorLog(e);
                return string.Empty;
            }
        }

        public async Task<string> ProjectHeaderCode(string projectCode)
        {
            try
            {
                var _projectCode = new SqlParameter()
                {
                    ParameterName = "@ProjectCode",
                    SqlDbType = System.Data.SqlDbType.VarChar,
                    Direction = System.Data.ParameterDirection.Input,
                    Size = 20,
                    Value = projectCode
                };


                var _parentProjectCode = new SqlParameter()
                {
                    ParameterName = "@ParentProjectCode",
                    SqlDbType = System.Data.SqlDbType.VarChar,
                    Size = 20,
                    Direction = System.Data.ParameterDirection.Output
                };

                using (SqlConnection _connection = new (Database.GetConnectionString()))
                {
                    _connection.Open();
                    using (SqlCommand _command = _connection.CreateCommand())
                    {
                        _command.CommandText = "Project.proc_Root";
                        _command.CommandType = CommandType.StoredProcedure;
                        _command.Parameters.Add(_projectCode);
                        _command.Parameters.Add(_parentProjectCode);

                        await _command.ExecuteNonQueryAsync();
                    }
                    _connection.Close();
                }

                return (string)_parentProjectCode.Value;

            }
            catch (Exception e)
            {
                await ErrorLog(e);
                return string.Empty;
            }
        }

        public async Task<string> GetNextProjectCode(string activityCode)
        {
            try
            {
                var _activityCode = new SqlParameter()
                {
                    ParameterName = "@ObjectCode",
                    SqlDbType = System.Data.SqlDbType.VarChar,
                    Direction = System.Data.ParameterDirection.Input,
                    Size = 50,
                    Value = activityCode
                };


                var _projectCode = new SqlParameter()
                {
                    ParameterName = "@ProjectCode",
                    SqlDbType = System.Data.SqlDbType.VarChar,
                    Size = 20,
                    Direction = System.Data.ParameterDirection.Output
                };

                using (SqlConnection _connection = new (Database.GetConnectionString()))
                {
                    _connection.Open();
                    using (SqlCommand _command = _connection.CreateCommand())
                    {
                        _command.CommandText = "Project.proc_NextCode";
                        _command.CommandType = CommandType.StoredProcedure;
                        _command.Parameters.Add(_activityCode);
                        _command.Parameters.Add(_projectCode);

                        await _command.ExecuteNonQueryAsync();
                    }
                    _connection.Close();
                }

                return (string)_projectCode.Value;

            }
            catch (Exception e)
            {
                await ErrorLog(e);
                return string.Empty;
            }
        }

        public async Task<string> ProjectCopy(string projectCode)
        {
            try
            {
                var _projectCode = new SqlParameter()
                {
                    ParameterName = "@FromProjectCode",
                    SqlDbType = System.Data.SqlDbType.VarChar,
                    Direction = System.Data.ParameterDirection.Input,
                    Size = 20,
                    Value = projectCode
                };


                var _parentProjectCode = new SqlParameter()
                {
                    ParameterName = "@ParentProjectCode",
                    SqlDbType = System.Data.SqlDbType.VarChar,
                    Size = 20,
                    Direction = System.Data.ParameterDirection.Output
                };

                using (SqlConnection _connection = new (Database.GetConnectionString()))
                {
                    _connection.Open();
                    using (SqlCommand _command = _connection.CreateCommand())
                    {
                        _command.CommandText = "Project.proc_Copy";
                        _command.CommandType = CommandType.StoredProcedure;
                        _command.Parameters.Add(_projectCode);
                        _command.Parameters.Add(_parentProjectCode);

                        await _command.ExecuteNonQueryAsync();
                    }
                    _connection.Close();
                }

                return (string)_parentProjectCode.Value;

            }
            catch (Exception e)
            {
                await ErrorLog(e);
                return string.Empty;
            }
        }

        public async Task<short> GetTaskAtttributeOrder(string projectCode)
        {
            try
            {
                var _projectCode = new SqlParameter()
                {
                    ParameterName = "@ProjectCode",
                    SqlDbType = System.Data.SqlDbType.VarChar,
                    Direction = System.Data.ParameterDirection.Input,
                    Size = 20,
                    Value = projectCode
                };

                var _printOrder = new SqlParameter()
                {
                    ParameterName = "@PrintOrder",
                    SqlDbType = System.Data.SqlDbType.SmallInt,
                    Direction = System.Data.ParameterDirection.Output
                };

                using (SqlConnection _connection = new (Database.GetConnectionString()))
                {
                    _connection.Open();
                    using (SqlCommand _command = _connection.CreateCommand())
                    {
                        _command.CommandText = "Project.proc_NextAttributeOrder";
                        _command.CommandType = CommandType.StoredProcedure;
                        _command.Parameters.Add(_projectCode);
                        _command.Parameters.Add(_printOrder);

                        await _command.ExecuteNonQueryAsync();
                    }
                    _connection.Close();
                }

                return (short)_printOrder.Value;

            }
            catch (Exception e)
            {
                await ErrorLog(e);
                return (short)10;
            }
        }

        public async Task<short> GetTaskOperationNumber(string projectCode)
        {
            try
            {
                var _projectCode = new SqlParameter()
                {
                    ParameterName = "@ProjectCode",
                    SqlDbType = System.Data.SqlDbType.VarChar,
                    Direction = System.Data.ParameterDirection.Input,
                    Size = 20,
                    Value = projectCode
                };

                var _operationNumber = new SqlParameter()
                {
                    ParameterName = "@OperationNumber",
                    SqlDbType = System.Data.SqlDbType.SmallInt,
                    Direction = System.Data.ParameterDirection.Output
                };

                using (SqlConnection _connection = new (Database.GetConnectionString()))
                {
                    _connection.Open();
                    using (SqlCommand _command = _connection.CreateCommand())
                    {
                        _command.CommandText = "Project.proc_NextOperationNumber";
                        _command.CommandType = CommandType.StoredProcedure;
                        _command.Parameters.Add(_projectCode);
                        _command.Parameters.Add(_operationNumber);

                        await _command.ExecuteNonQueryAsync();
                    }
                    _connection.Close();
                }

                return (short)_operationNumber.Value;

            }
            catch (Exception e)
            {
                await ErrorLog(e);
                return (short)10;
            }
        }

        public async Task<decimal> GetTaskCost(string projectCode)
        {
            try
            {
                var _projectCode = new SqlParameter()
                {
                    ParameterName = "@ProjectCode",
                    SqlDbType = System.Data.SqlDbType.VarChar,
                    Direction = System.Data.ParameterDirection.Input,
                    Size = 20,
                    Value = projectCode
                };

                var _totalCost = new SqlParameter()
                {
                    ParameterName = "@TotalCost",
                    SqlDbType = System.Data.SqlDbType.Decimal,
                    Size = 18,
                    Precision = 5,
                    Direction = System.Data.ParameterDirection.Output
                };

                using (SqlConnection _connection = new (Database.GetConnectionString()))
                {
                    _connection.Open();
                    using (SqlCommand _command = _connection.CreateCommand())
                    {
                        _command.CommandText = "Project.proc_Cost";
                        _command.CommandType = CommandType.StoredProcedure;
                        _command.Parameters.Add(_projectCode);
                        _command.Parameters.Add(_totalCost);

                        await _command.ExecuteNonQueryAsync();
                    }
                    _connection.Close();
                }

                return (decimal)_totalCost.Value;

            }
            catch (Exception e)
            {
                await ErrorLog(e);
                return (decimal)0;
            }
        }

        public async Task<string> ProjectPay(string projectCode, bool postPayment)
        {
            try
            {
                var _invoiceNumber = new SqlParameter()
                {
                    ParameterName = "@ProjectCode",
                    SqlDbType = System.Data.SqlDbType.VarChar,
                    Direction = System.Data.ParameterDirection.Input,
                    Size = 20,
                    Value = projectCode
                };

                var _postPayment = new SqlParameter()
                {
                    ParameterName = "@Post",
                    SqlDbType = System.Data.SqlDbType.Bit,
                    Direction = System.Data.ParameterDirection.Input,
                    Value = postPayment
                };

                var _paymentCode = new SqlParameter()
                {
                    ParameterName = "@PaymentCode",
                    SqlDbType = System.Data.SqlDbType.VarChar,
                    Direction = System.Data.ParameterDirection.Output,
                    Size = 20
                };

                using (SqlConnection _connection = new (Database.GetConnectionString()))
                {
                    _connection.Open();
                    using (SqlCommand _command = _connection.CreateCommand())
                    {
                        _command.CommandText = "Project.proc_Pay";
                        _command.CommandType = CommandType.StoredProcedure;
                        _command.Parameters.Add(_invoiceNumber);
                        _command.Parameters.Add(_postPayment);
                        _command.Parameters.Add(_paymentCode);

                        await _command.ExecuteNonQueryAsync();
                    }
                    _connection.Close();
                }

                return (string)_paymentCode.Value;
            }
            catch (Exception e)
            {
                await ErrorLog(e);
                return string.Empty;
            }
        }

        public async Task<string> TaskTaxCodeDefault(string accountCode, string cashCode)
        {
            try
            {
                var _accountCode = new SqlParameter()
                {
                    ParameterName = "@SubjectCode",
                    SqlDbType = System.Data.SqlDbType.VarChar,
                    Direction = System.Data.ParameterDirection.Input,
                    Size = 10,
                    Value = accountCode
                };

                var _cashCode = new SqlParameter()
                {
                    ParameterName = "@CashCode",
                    SqlDbType = System.Data.SqlDbType.VarChar,
                    Direction = System.Data.ParameterDirection.Input,
                    Size = 10,
                    Value = cashCode
                };


                var _taxCode = new SqlParameter()
                {
                    ParameterName = "@TaxCode",
                    SqlDbType = System.Data.SqlDbType.VarChar,
                    Direction = System.Data.ParameterDirection.Output,
                    Size = 10
                };
                using (SqlConnection _connection = new (Database.GetConnectionString()))
                {
                    _connection.Open();
                    using (SqlCommand _command = _connection.CreateCommand())
                    {
                        _command.CommandText = "Project.proc_DefaultTaxCode";
                        _command.CommandType = CommandType.StoredProcedure;
                        _command.Parameters.Add(_accountCode);
                        _command.Parameters.Add(_cashCode);
                        _command.Parameters.Add(_taxCode);

                        await _command.ExecuteNonQueryAsync();
                    }
                    _connection.Close();
                }

                return (string)_taxCode.Value;
            }
            catch (Exception e)
            {
                await ErrorLog(e);
                return string.Empty;
            }
        }

        public async Task<NodeEnum.InvoiceType> TaskInvoiceTypeDefault(string projectCode)
        {
            try
            {
                var _projectCode = new SqlParameter()
                {
                    ParameterName = "@ProjectCode",
                    SqlDbType = System.Data.SqlDbType.VarChar,
                    Direction = System.Data.ParameterDirection.Input,
                    Size = 20,
                    Value = projectCode
                };

                var _invoiceType = new SqlParameter()
                {
                    ParameterName = "@InvoiceTypeCode",
                    SqlDbType = System.Data.SqlDbType.SmallInt,
                    Direction = System.Data.ParameterDirection.Output
                };

                using (SqlConnection _connection = new (Database.GetConnectionString()))
                {
                    _connection.Open();
                    using (SqlCommand _command = _connection.CreateCommand())
                    {
                        _command.CommandText = "Project.proc_DefaultInvoiceType";
                        _command.CommandType = CommandType.StoredProcedure;
                        _command.Parameters.Add(_projectCode);
                        _command.Parameters.Add(_invoiceType);

                        await _command.ExecuteNonQueryAsync();
                    }
                    _connection.Close();
                }

                return (NodeEnum.InvoiceType)_invoiceType.Value;
            }
            catch (Exception e)
            {
                await ErrorLog(e);
                return NodeEnum.InvoiceType.SalesInvoice;
            }
        }

        public async Task<NodeEnum.DocType> TaskDocTypeDefault(string projectCode)
        {
            try
            {
                var _projectCode = new SqlParameter()
                {
                    ParameterName = "@ProjectCode",
                    SqlDbType = System.Data.SqlDbType.VarChar,
                    Direction = System.Data.ParameterDirection.Input,
                    Size = 20,
                    Value = projectCode
                };

                var _docType = new SqlParameter()
                {
                    ParameterName = "@DocTypeCode",
                    SqlDbType = System.Data.SqlDbType.SmallInt,
                    Direction = System.Data.ParameterDirection.Output
                };

                using (SqlConnection _connection = new (Database.GetConnectionString()))
                {
                    _connection.Open();
                    using (SqlCommand _command = _connection.CreateCommand())
                    {
                        _command.CommandText = "Project.proc_DefaultDocType";
                        _command.CommandType = CommandType.StoredProcedure;
                        _command.Parameters.Add(_projectCode);
                        _command.Parameters.Add(_docType);

                        await _command.ExecuteNonQueryAsync();
                    }
                    _connection.Close();
                }

                return (NodeEnum.DocType)_docType.Value;
            }
            catch (Exception e)
            {
                await ErrorLog(e);
                return NodeEnum.DocType.SalesOrder;
            }
        }

        public async Task<DateTime> ProjectPaymentOnDefault(string accountCode, DateTime actionOn)
        {
            try
            {
                var _accountCode = new SqlParameter()
                {
                    ParameterName = "@SubjectCode",
                    SqlDbType = System.Data.SqlDbType.VarChar,
                    Direction = System.Data.ParameterDirection.Input,
                    Size = 10,
                    Value = accountCode
                };

                var _actionOn = new SqlParameter()
                {
                    ParameterName = "@ActionOn",
                    SqlDbType = System.Data.SqlDbType.DateTime,
                    Direction = System.Data.ParameterDirection.Input,
                    Value = actionOn
                };

                var _paymentOn = new SqlParameter()
                {
                    ParameterName = "@PaymentOn",
                    SqlDbType = System.Data.SqlDbType.DateTime,
                    Direction = System.Data.ParameterDirection.Output
                };


                using (SqlConnection _connection = new (Database.GetConnectionString()))
                {
                    _connection.Open();
                    using (SqlCommand _command = _connection.CreateCommand())
                    {
                        _command.CommandText = "Project.proc_DefaultPaymentOn";
                        _command.CommandType = CommandType.StoredProcedure;
                        _command.Parameters.Add(_accountCode);
                        _command.Parameters.Add(_actionOn);
                        _command.Parameters.Add(_paymentOn);

                        await _command.ExecuteNonQueryAsync();
                    }
                    _connection.Close();
                }

                return (DateTime)_paymentOn.Value;
            }
            catch (Exception e)
            {
                await ErrorLog(e);
                return actionOn;
            }
        }

        public async Task<string> TaskEmailAddress(string projectCode)
        {
            try
            {
                var _projectCode = new SqlParameter()
                {
                    ParameterName = "@ProjectCode",
                    SqlDbType = System.Data.SqlDbType.VarChar,
                    Direction = System.Data.ParameterDirection.Input,
                    Size = 20,
                    Value = projectCode
                };

                var _emailAddress = new SqlParameter()
                {
                    ParameterName = "@EmailAddress",
                    SqlDbType = System.Data.SqlDbType.VarChar,
                    Size = 255,
                    Direction = System.Data.ParameterDirection.Output
                };

                using (SqlConnection _connection = new (Database.GetConnectionString()))
                {
                    _connection.Open();
                    using (SqlCommand _command = _connection.CreateCommand())
                    {
                        _command.CommandText = "Project.proc_EmailAddress";
                        _command.CommandType = CommandType.StoredProcedure;
                        _command.Parameters.Add(_projectCode);
                        _command.Parameters.Add(_emailAddress);

                        await _command.ExecuteNonQueryAsync();
                    }
                    _connection.Close();
                }

                return (string)_emailAddress.Value;
            }
            catch (Exception e)
            {
                await ErrorLog(e);
                return string.Empty;
            }
        }
        #endregion

        #region logs
        public async Task<string> ErrorLog(Exception e)
        {
            static string ParseString(string message)
            {
                char[] source = message.ToCharArray();
                string target = string.Empty;

                for (int i = 0; i < source.Length; i++)
                {
                    if (source[i] == ',')
                        target += ';';
                    else if (source[i] > 31 && source[i] < 127)
                        target += source[i];
                    else
                        target += '\x0020';
                }

                return target;
            }

            try
            {
                StringBuilder eventMessage = new();
                
                eventMessage.AppendLine($"Message: {e.Message}");
#if DEBUG
                eventMessage.AppendLine($". Code: {e.HResult}");
                eventMessage.AppendLine($". Source: {e.Source}");
                eventMessage.AppendLine($". Stack Trace: {e?.StackTrace}");
                
                if (e.InnerException != null)
                    eventMessage.AppendLine($". Inner Exception: {ParseString(e.InnerException.Message)}");
#endif
                return await EventLog(NodeEnum.EventType.IsError, eventMessage.ToString());
            }
            catch
            {
                return string.Empty;
            }
        }

        public async Task<string> EventLog(NodeEnum.EventType eventType, string eventMessage, string insertedBy = null)
        {
            var _eventMessage = new SqlParameter()
            {
                ParameterName = "@EventMessage",
                SqlDbType = System.Data.SqlDbType.VarChar,
                Direction = System.Data.ParameterDirection.Input,
                Size = eventMessage.Length,
                Value = eventMessage
            };

            var _eventType = new SqlParameter()
            {
                ParameterName = "@EventTypeCode",
                SqlDbType = System.Data.SqlDbType.SmallInt,
                Direction = System.Data.ParameterDirection.Input,
                Value = eventType
            };

            var _logCode = new SqlParameter()
            {
                ParameterName = "@LogCode",
                SqlDbType = System.Data.SqlDbType.VarChar,
                Direction = System.Data.ParameterDirection.Output,
                Size = 20,
                Value = null
            };

            var _insertedBy = new SqlParameter()
            {
                ParameterName = "@InsertedBy",
                SqlDbType = System.Data.SqlDbType.NVarChar,
                Direction = System.Data.ParameterDirection.Input,
                Size = 50,
                Value = string.IsNullOrWhiteSpace(insertedBy) ? DBNull.Value : insertedBy
            };

            using (SqlConnection _connection = new (Database.GetConnectionString()))
            {
                _connection.Open();
                using (SqlCommand _command = _connection.CreateCommand())
                {
                    _command.CommandText = "App.proc_EventLog";
                    _command.CommandType = CommandType.StoredProcedure;

                    _command.Parameters.Add(_eventMessage);
                    _command.Parameters.Add(_eventType);
                    _command.Parameters.Add(_logCode);
                    _command.Parameters.Add(_insertedBy);
                    await _command.ExecuteNonQueryAsync();
                }
                _connection.Close();
            }

            return _logCode.Value == null ? string.Empty : (string)_logCode.Value;
        }

        #endregion

        #region config
        public async Task InitializeNode(bool clearOperationalHistory = false)
        {
            try
            {
                using SqlConnection _connection = new(Database.GetConnectionString());
                _connection.Open();

                using (SqlCommand command = _connection.CreateCommand())
                {
                    command.CommandText = "App.proc_NodeDataInit";
                    command.CommandType = CommandType.StoredProcedure;
                    command.CommandTimeout = 300;
                    command.Parameters.Add(new SqlParameter("@ClearOperationalHistory", SqlDbType.Bit)
                    {
                        Value = clearOperationalHistory
                    });
                    await command.ExecuteNonQueryAsync();
                }

            }
            catch (Exception e)
            {
                await ErrorLog(e);
                throw;
            }
        }

        public async Task ConfigureNode(string accountCode,
                                    string businessName,
                                    string fullName,
                                    string businessAddress,
                                    string businessEmailAddress,
                                    string userEmailAddress,
                                    string phoneNumber,
                                    string companyNumber,
                                    string vatNumber,
                                    string calendarCode,
                                    string jurisdictionCode,
                                    string uocName,
                                    bool isLive = true)
        {
            try
            {
                string unitOfCharge = await App_tbUocs.Where(u => u.UocName == uocName).Select(u => u.UnitOfCharge).SingleAsync();

                using SqlConnection _connection = new(Database.GetConnectionString());
                _connection.Open();

                using (SqlCommand command = _connection.CreateCommand())
                {
                    command.CommandText = "App.proc_NodeBusinessInit";
                    command.CommandType = CommandType.StoredProcedure;

                    SqlParameter p1 = command.CreateParameter();
                    p1.DbType = DbType.String;
                    p1.ParameterName = "@SubjectCode";
                    p1.Value = accountCode;
                    command.Parameters.Add(p1);

                    SqlParameter p2 = command.CreateParameter();
                    p2.DbType = DbType.String;
                    p2.ParameterName = "@BusinessName";
                    p2.Value = businessName;
                    command.Parameters.Add(p2);

                    SqlParameter p3 = command.CreateParameter();
                    p3.DbType = DbType.String;
                    p3.ParameterName = "@FullName";
                    p3.Value = fullName;
                    command.Parameters.Add(p3);

                    SqlParameter p4 = command.CreateParameter();
                    p4.DbType = DbType.String;
                    p4.ParameterName = "@BusinessAddress";
                    p4.Value = businessAddress;
                    command.Parameters.Add(p4);

                    SqlParameter p5 = command.CreateParameter();
                    p5.DbType = DbType.String;
                    p5.ParameterName = "@BusinessEmailAddress";
                    p5.Value = businessEmailAddress;
                    command.Parameters.Add(p5);

                    SqlParameter p6 = command.CreateParameter();
                    p6.DbType = DbType.String;
                    p6.ParameterName = "@UserEmailAddress";
                    p6.Value = userEmailAddress;
                    command.Parameters.Add(p6);

                    SqlParameter p7 = command.CreateParameter();
                    p7.DbType = DbType.String;
                    p7.ParameterName = "@PhoneNumber";
                    p7.Value = phoneNumber;
                    command.Parameters.Add(p7);

                    SqlParameter p8 = command.CreateParameter();
                    p8.DbType = DbType.String;
                    p8.ParameterName = "@CompanyNumber";
                    p8.Value = companyNumber;
                    command.Parameters.Add(p8);

                    SqlParameter p9 = command.CreateParameter();
                    p9.DbType = DbType.String;
                    p9.ParameterName = "@VatNumber";
                    p9.Value = vatNumber;
                    command.Parameters.Add(p9);

                    SqlParameter p10 = command.CreateParameter();
                    p10.DbType = DbType.String;
                    p10.ParameterName = "@CalendarCode";
                    p10.Value = calendarCode;
                    command.Parameters.Add(p10);

                    SqlParameter p11 = command.CreateParameter();
                    p11.DbType = DbType.String;
                    p11.ParameterName = "@JurisdictionCode";
                    p11.Value = jurisdictionCode;
                    command.Parameters.Add(p11);

                    SqlParameter p12 = command.CreateParameter();
                    p12.DbType = DbType.String;
                    p12.ParameterName = "@UnitOfCharge";
                    p12.Value = unitOfCharge;
                    command.Parameters.Add(p12);

                    SqlParameter p13 = command.CreateParameter();
                    p13.DbType = DbType.Boolean;
                    p13.ParameterName = "@IsLive";
                    p13.Value = isLive;
                    command.Parameters.Add(p13);

                    await command.ExecuteNonQueryAsync();

                }
                _connection.Close();
            }
            catch (Exception e)
            {
                await ErrorLog(e);
                throw;
            }
        }

        public async Task InstallBasicSetup(string templateCode,
                                        short financialMonth,
                                        string govSubjectName,
                                        string bankName,
                                        string bankAddress,
                                        string dummyAccount,
                                        string currentAccount,
                                        string ca_SortCode,
                                        string ca_AccountNumber,
                                        string reserveAccount,
                                        string ra_SortCode,
                                        string ra_AccountNumber,
                                        bool isVatRegistered,
                                        decimal? expectedAnnualProfit,
                                        DateTime asOfDate)
        {
            try
            {
                NodeEnum.CoinType coinType = NodeEnum.CoinType.Fiat;

                using SqlConnection _connection = new(Database.GetConnectionString());
                _connection.Open();
                using (SqlCommand command = _connection.CreateCommand())
                {
                    command.CommandText = "App.proc_BasicSetup";
                    command.CommandType = CommandType.StoredProcedure;

                    SqlParameter pk = command.CreateParameter();
                    pk.DbType = DbType.String;
                    pk.ParameterName = "@TemplateCode";
                    pk.Value = templateCode;
                    command.Parameters.Add(pk);

                    SqlParameter p0 = command.CreateParameter();
                    p0.DbType = DbType.Int16;
                    p0.ParameterName = "@FinancialMonth";
                    p0.Value = financialMonth;
                    command.Parameters.Add(p0);

                    SqlParameter p1 = command.CreateParameter();
                    p1.DbType = DbType.Int16;
                    p1.ParameterName = "@CoinTypeCode";
                    p1.Value = (short)coinType;
                    command.Parameters.Add(p1);

                    SqlParameter p2 = command.CreateParameter();
                    p2.DbType = DbType.String;
                    p2.ParameterName = "@GovAccountName";
                    p2.Value = govSubjectName;
                    command.Parameters.Add(p2);

                    SqlParameter p3 = command.CreateParameter();
                    p3.DbType = DbType.String;
                    p3.ParameterName = "@BankName";
                    p3.Value = bankName;
                    command.Parameters.Add(p3);

                    SqlParameter p4 = command.CreateParameter();
                    p4.DbType = DbType.String;
                    p4.ParameterName = "@BankAddress";
                    p4.Value = bankAddress;
                    command.Parameters.Add(p4);

                    SqlParameter p5 = command.CreateParameter();
                    p5.DbType = DbType.String;
                    p5.ParameterName = "@DummyAccount";
                    p5.Value = dummyAccount;
                    command.Parameters.Add(p5);

                    SqlParameter p6 = command.CreateParameter();
                    p6.DbType = DbType.String;
                    p6.ParameterName = "@CurrentAccount";
                    p6.Value = currentAccount;
                    command.Parameters.Add(p6);

                    SqlParameter p7 = command.CreateParameter();
                    p7.DbType = DbType.String;
                    p7.ParameterName = "@CA_SortCode";
                    p7.Value = ca_SortCode;
                    command.Parameters.Add(p7);

                    SqlParameter p8 = command.CreateParameter();
                    p8.DbType = DbType.String;
                    p8.ParameterName = "@CA_AccountNumber";
                    p8.Value = ca_AccountNumber;
                    command.Parameters.Add(p8);

                    SqlParameter p9 = command.CreateParameter();
                    p9.DbType = DbType.String;
                    p9.ParameterName = "@ReserveAccount";
                    p9.Value = reserveAccount;
                    command.Parameters.Add(p9);

                    SqlParameter p10 = command.CreateParameter();
                    p10.DbType = DbType.String;
                    p10.ParameterName = "@RA_SortCode";
                    p10.Value = ra_SortCode;
                    command.Parameters.Add(p10);

                    SqlParameter p11 = command.CreateParameter();
                    p11.DbType = DbType.String;
                    p11.ParameterName = "@RA_AccountNumber";
                    p11.Value = ra_AccountNumber;
                    command.Parameters.Add(p11);

                    SqlParameter p12 = command.CreateParameter();
                    p12.DbType = DbType.Boolean;
                    p12.ParameterName = "@IsVatRegistered";
                    p12.Value = isVatRegistered;
                    command.Parameters.Add(p12);

                    SqlParameter p13 = command.CreateParameter();
                    p13.DbType = DbType.Decimal;
                    p13.ParameterName = "@ExpectedAnnualProfit";
                    p13.Precision = 18;
                    p13.Scale = 2;
                    p13.Value = expectedAnnualProfit.HasValue ? expectedAnnualProfit.Value : DBNull.Value;
                    command.Parameters.Add(p13);

                    SqlParameter p14 = command.CreateParameter();
                    p14.DbType = DbType.Date;
                    p14.ParameterName = "@AsOfDate";
                    p14.Value = asOfDate.Date;
                    command.Parameters.Add(p14);

                    await command.ExecuteNonQueryAsync();
                }
                _connection.Close();
            }
            catch (Exception e)
            {
                await ErrorLog(e);
                throw;
            }
        }

        public async Task GenerateSyntheticDataset
        (
            bool isCompany = true,
            bool useStdCompanyTemplate = false,
            bool? isVatRegistered = null,
            int misOrdersPerMonth = 2,
            int monthsForward = 3,
            decimal priceRatio = 1.0000000m,
            decimal quantityRatio = 1.0000000m,
            decimal floatRatio = 0.25m,
            bool enableDividends = true,
            DateTime? asOfDate = null,
            DateTime? companyIncorporationDate = null
        )
        {
            try
            {
                bool enableProjects = true;
                bool enableInvoices = true;
                bool enableProjectPayments = true;
                bool enablePayables = true;
                bool enableMiscPayments = true;
                bool enableWages = true;
                bool enableExpenses = true;
                bool enableAssets = true;
                bool enableTax = true;
                bool enableTransfers = true;
                bool enableOpeningBalance = true;

                using SqlConnection _connection = new(Database.GetConnectionString());
                _connection.Open();

                using (SqlCommand command = _connection.CreateCommand())
                {
                    command.CommandText = "App.proc_DatasetSyntheticMIS";
                    command.CommandType = CommandType.StoredProcedure;
                    command.CommandTimeout = 600;

                    SqlParameter p0 = command.CreateParameter();
                    p0.DbType = DbType.Boolean;
                    p0.ParameterName = "@IsCompany";
                    p0.Value = isCompany;
                    command.Parameters.Add(p0);

                    SqlParameter p1 = command.CreateParameter();
                    p1.DbType = DbType.Boolean;
                    p1.ParameterName = "@IsVatRegistered";
                    p1.Value = isVatRegistered.HasValue ? isVatRegistered.Value : DBNull.Value;
                    command.Parameters.Add(p1);

                    SqlParameter p2 = command.CreateParameter();
                    p2.DbType = DbType.Int32;
                    p2.ParameterName = "@MisOrdersPerMonth";
                    p2.Value = misOrdersPerMonth;
                    command.Parameters.Add(p2);

                    SqlParameter p3 = command.CreateParameter();
                    p3.DbType = DbType.Int32;
                    p3.ParameterName = "@MonthsForward";
                    p3.Value = monthsForward;
                    command.Parameters.Add(p3);

                    SqlParameter p4 = command.CreateParameter();
                    p4.DbType = DbType.Decimal;
                    p4.ParameterName = "@PriceRatio";
                    p4.Value = priceRatio;
                    command.Parameters.Add(p4);

                    SqlParameter p5 = command.CreateParameter();
                    p5.DbType = DbType.Decimal;
                    p5.ParameterName = "@QuantityRatio";
                    p5.Value = quantityRatio;
                    command.Parameters.Add(p5);

                    SqlParameter p6 = command.CreateParameter();
                    p6.DbType = DbType.Decimal;
                    p6.ParameterName = "@FloatRatio";
                    p6.Value = floatRatio;
                    command.Parameters.Add(p6);

                    SqlParameter p7 = command.CreateParameter();
                    p7.DbType = DbType.Boolean;
                    p7.ParameterName = "@EnableProjects";
                    p7.Value = enableProjects;
                    command.Parameters.Add(p7);

                    SqlParameter p8 = command.CreateParameter();
                    p8.DbType = DbType.Boolean;
                    p8.ParameterName = "@EnableInvoices";
                    p8.Value = enableInvoices;
                    command.Parameters.Add(p8);

                    SqlParameter p9 = command.CreateParameter();
                    p9.DbType = DbType.Boolean;
                    p9.ParameterName = "@EnableProjectPayments";
                    p9.Value = enableProjectPayments;
                    command.Parameters.Add(p9);

                    SqlParameter p10 = command.CreateParameter();
                    p10.DbType = DbType.Boolean;
                    p10.ParameterName = "@EnablePayables";
                    p10.Value = enablePayables;
                    command.Parameters.Add(p10);

                    SqlParameter p11 = command.CreateParameter();
                    p11.DbType = DbType.Boolean;
                    p11.ParameterName = "@EnableMiscPayments";
                    p11.Value = enableMiscPayments;
                    command.Parameters.Add(p11);

                    SqlParameter p12 = command.CreateParameter();
                    p12.DbType = DbType.Boolean;
                    p12.ParameterName = "@EnableWages";
                    p12.Value = enableWages;
                    command.Parameters.Add(p12);

                    SqlParameter p13 = command.CreateParameter();
                    p13.DbType = DbType.Boolean;
                    p13.ParameterName = "@EnableExpenses";
                    p13.Value = enableExpenses;
                    command.Parameters.Add(p13);

                    SqlParameter p14 = command.CreateParameter();
                    p14.DbType = DbType.Boolean;
                    p14.ParameterName = "@EnableAssets";
                    p14.Value = enableAssets;
                    command.Parameters.Add(p14);

                    SqlParameter p15 = command.CreateParameter();
                    p15.DbType = DbType.Boolean;
                    p15.ParameterName = "@EnableTax";
                    p15.Value = enableTax;
                    command.Parameters.Add(p15);

                    SqlParameter p16 = command.CreateParameter();
                    p16.DbType = DbType.Boolean;
                    p16.ParameterName = "@EnableTransfers";
                    p16.Value = enableTransfers;
                    command.Parameters.Add(p16);

                    SqlParameter p17 = command.CreateParameter();
                    p17.DbType = DbType.Boolean;
                    p17.ParameterName = "@EnableOpeningBalance";
                    p17.Value = enableOpeningBalance;
                    command.Parameters.Add(p17);

                    SqlParameter p18 = command.CreateParameter();
                    p18.DbType = DbType.Boolean;
                    p18.ParameterName = "@UseStdCompanyTemplate";
                    p18.Value = useStdCompanyTemplate;
                    command.Parameters.Add(p18);

                    SqlParameter p19 = command.CreateParameter();
                    p19.DbType = DbType.Boolean;
                    p19.ParameterName = "@EnableDividends";
                    p19.Value = enableDividends;
                    command.Parameters.Add(p19);

                    SqlParameter p20 = command.CreateParameter();
                    p20.DbType = DbType.Date;
                    p20.ParameterName = "@AsOfDate";
                    p20.Value = asOfDate.HasValue ? asOfDate.Value.Date : DBNull.Value;
                    command.Parameters.Add(p20);

                    SqlParameter p21 = command.CreateParameter();
                    p21.DbType = DbType.Date;
                    p21.ParameterName = "@CompanyIncorporationDate";
                    p21.Value = companyIncorporationDate.HasValue
                        ? companyIncorporationDate.Value.Date
                        : DBNull.Value;
                    command.Parameters.Add(p21);

                    await command.ExecuteNonQueryAsync();
                }

                _connection.Close();
            }
            catch (Exception e)
            {
                await ErrorLog(e);
                throw;
            }
        }
        #endregion

        #region Users
        public async Task<string> UserIdDefault(string userName)
        {
            try
            {
                var _userName = new SqlParameter() {
                    ParameterName = "@UserName",
                    SqlDbType = SqlDbType.VarChar,
                    Direction = ParameterDirection.Input,
                    Size = 100,
                    Value = userName
                };

                var _userId = new SqlParameter() {
                    ParameterName = "@UserId",
                    SqlDbType = SqlDbType.VarChar,
                    Direction = ParameterDirection.Output,
                    Size = 10
                };

                using (SqlConnection _connection = new(Database.GetConnectionString()))
                {
                    _connection.Open();
                    using (SqlCommand _command = _connection.CreateCommand())
                    {
                        _command.CommandText = "Usr.proc_DefaultUserId";
                        _command.CommandType = CommandType.StoredProcedure;
                        _command.Parameters.Add(_userName);
                        _command.Parameters.Add(_userId);

                        await _command.ExecuteNonQueryAsync();
                    }
                    _connection.Close();
                }

                return (string)_userId.Value;
            }
            catch (Exception e)
            {
                await ErrorLog(e);
                return string.Empty;
            }
        }
        #endregion

        #region Tax
        public async Task TaxTagMapValidate(string taxSourceCode)
        {
            try
            {
                var _taxSourceCode = new SqlParameter() {
                    ParameterName = "@TaxSourceCode",
                    SqlDbType = System.Data.SqlDbType.NVarChar,
                    Direction = System.Data.ParameterDirection.Input,
                    Size = 10,
                    Value = taxSourceCode
                };

                using (SqlConnection _connection = new(Database.GetConnectionString()))
                {
                    _connection.Open();
                    using (SqlCommand _command = _connection.CreateCommand())
                    {
                        _command.CommandText = "Cash.proc_TaxTagMapValidate";
                        _command.CommandType = CommandType.StoredProcedure;
                        _command.Parameters.Add(_taxSourceCode);

                        await _command.ExecuteNonQueryAsync();
                    }
                    _connection.Close();
                }
            }
            catch (Exception e)
            {
                await ErrorLog(e);
            }
        }

        public async Task<bool> AdjustTax(DateTime startOn, NodeEnum.TaxType taxType, decimal taxAdjustment, string taxAdjustmentNote)
        {
            try
            {
                var _startOn = new SqlParameter() {
                    ParameterName = "@StartOn",
                    SqlDbType = System.Data.SqlDbType.DateTime,
                    Direction = System.Data.ParameterDirection.Input,
                    Value = startOn
                };

                var _taxTypeCode = new SqlParameter() {
                    ParameterName = "@TaxTypeCode",
                    SqlDbType = System.Data.SqlDbType.SmallInt,
                    Direction = System.Data.ParameterDirection.Input,
                    Value = (short)taxType
                };

                var _taxAdjustment = new SqlParameter() {
                    ParameterName = "@TaxAdjustment",
                    SqlDbType = System.Data.SqlDbType.Decimal,
                    Direction = System.Data.ParameterDirection.Input,
                    Value = taxAdjustment
                };

                var _taxAdjustmentNote = new SqlParameter() {
                    ParameterName = "@TaxAdjustmentNote",
                    SqlDbType = System.Data.SqlDbType.NVarChar,
                    Direction = System.Data.ParameterDirection.Input,
                    Size = -1,
                    Value = string.IsNullOrWhiteSpace(taxAdjustmentNote) ? DBNull.Value : taxAdjustmentNote.Trim()
                };

                using (SqlConnection _connection = new(Database.GetConnectionString()))
                {
                    _connection.Open();
                    using (SqlCommand _command = _connection.CreateCommand())
                    {
                        _command.CommandText = "Cash.proc_TaxAdjustment";
                        _command.CommandType = CommandType.StoredProcedure;
                        _command.Parameters.Add(_startOn);
                        _command.Parameters.Add(_taxTypeCode);
                        _command.Parameters.Add(_taxAdjustment);
                        _command.Parameters.Add(_taxAdjustmentNote);

                        await _command.ExecuteNonQueryAsync();
                    }
                    _connection.Close();
                }

                return true;

            }
            catch (Exception e)
            {
                await ErrorLog(e);
                return false;
            }
        }

        public async Task<bool> TaxRate(DateTime startOn, DateTime endOn, float taxRate)
        {
            try
            {
                var _startOn = new SqlParameter() {
                    ParameterName = "@StartOn",
                    SqlDbType = System.Data.SqlDbType.DateTime,
                    Direction = System.Data.ParameterDirection.Input,
                    Value = startOn
                };

                var _endOn = new SqlParameter() {
                    ParameterName = "@EndOn",
                    SqlDbType = System.Data.SqlDbType.DateTime,
                    Direction = System.Data.ParameterDirection.Input,
                    Value = endOn
                };

                var _taxRate = new SqlParameter() {
                    ParameterName = "@BusinessTaxRate",
                    SqlDbType = System.Data.SqlDbType.Real,
                    Direction = System.Data.ParameterDirection.Input,
                    Value = taxRate
                };

                using (SqlConnection _connection = new(Database.GetConnectionString()))
                {
                    _connection.Open();
                    using (SqlCommand _command = _connection.CreateCommand())
                    {
                        _command.CommandText = "App.proc_TaxRates";
                        _command.CommandType = CommandType.StoredProcedure;
                        _command.Parameters.Add(_startOn);
                        _command.Parameters.Add(_endOn);
                        _command.Parameters.Add(_taxRate);

                        await _command.ExecuteNonQueryAsync();
                    }
                    _connection.Close();
                }

                return true;

            }
            catch (Exception e)
            {
                await ErrorLog(e);
                return false;
            }
        }

        public async Task<bool> YearPeriodTaxUkSet(
            DateTime startOn,
            DateTime endOn,
            decimal corporationTaxMainRate,
            decimal corporationTaxSmallProfitsRate,
            decimal corporationTaxMarginalReliefFraction,
            decimal corporationTaxLowerLimit,
            decimal corporationTaxUpperLimit)
        {
            try
            {
                using SqlConnection connection = new(Database.GetConnectionString());
                await connection.OpenAsync();

                using SqlCommand command = connection.CreateCommand();
                command.CommandText = "App.proc_YearPeriodTaxUkSet";
                command.CommandType = CommandType.StoredProcedure;

                command.Parameters.Add(new SqlParameter("@StartOn", SqlDbType.DateTime) { Value = startOn });
                command.Parameters.Add(new SqlParameter("@EndOn", SqlDbType.DateTime) { Value = endOn });
                command.Parameters.Add(new SqlParameter("@CorporationTaxMainRate", SqlDbType.Decimal)
                {
                    Precision = 9,
                    Scale = 6,
                    Value = corporationTaxMainRate
                });
                command.Parameters.Add(new SqlParameter("@CorporationTaxSmallProfitsRate", SqlDbType.Decimal)
                {
                    Precision = 9,
                    Scale = 6,
                    Value = corporationTaxSmallProfitsRate
                });
                command.Parameters.Add(new SqlParameter("@CorporationTaxMarginalReliefFraction", SqlDbType.Decimal)
                {
                    Precision = 9,
                    Scale = 6,
                    Value = corporationTaxMarginalReliefFraction
                });
                command.Parameters.Add(new SqlParameter("@CorporationTaxLowerLimit", SqlDbType.Decimal)
                {
                    Precision = 28,
                    Scale = 5,
                    Value = corporationTaxLowerLimit
                });
                command.Parameters.Add(new SqlParameter("@CorporationTaxUpperLimit", SqlDbType.Decimal)
                {
                    Precision = 28,
                    Scale = 5,
                    Value = corporationTaxUpperLimit
                });

                await command.ExecuteNonQueryAsync();
                return true;
            }
            catch (Exception e)
            {
                await ErrorLog(e);
                return false;
            }
        }

        public async Task<bool> YearPeriodTaxUkAvailable()
        {
            try
            {
                using SqlConnection connection = new(Database.GetConnectionString());
                await connection.OpenAsync();

                using SqlCommand command = connection.CreateCommand();
                command.CommandText = "SELECT CONVERT(bit, CASE WHEN OBJECT_ID(N'App.tbYearPeriodTaxUk', N'U') IS NULL THEN 0 ELSE 1 END);";
                command.CommandType = CommandType.Text;

                return Convert.ToBoolean(await command.ExecuteScalarAsync());
            }
            catch (Exception e)
            {
                await ErrorLog(e);
                return false;
            }
        }

        public async Task<DateTime?> YearPeriodTaxUkPublishedThrough()
        {
            try
            {
                using SqlConnection connection = new(Database.GetConnectionString());
                await connection.OpenAsync();

                using SqlCommand command = connection.CreateCommand();
                command.CommandText = "SELECT MAX(EffectiveTo) FROM App.vwYearPeriodTaxUkSeed WHERE IsProvisional = 0;";
                command.CommandType = CommandType.Text;

                var value = await command.ExecuteScalarAsync();
                return value is null || value == DBNull.Value ? null : Convert.ToDateTime(value);
            }
            catch (Exception e)
            {
                await ErrorLog(e);
                return null;
            }
        }

        public async Task<string> TaxCodeDefault(string taxDescription)
        {
            try
            {
                taxDescription ??= string.Empty;

                var _taxDescription = new SqlParameter() {
                    ParameterName = "@TaxDescription",
                    SqlDbType = System.Data.SqlDbType.NVarChar,
                    Direction = System.Data.ParameterDirection.Input,
                    Size = 100,
                    Value = taxDescription
                };

                var _taxCode = new SqlParameter() {
                    ParameterName = "@TaxCode",
                    SqlDbType = System.Data.SqlDbType.NVarChar,
                    Direction = System.Data.ParameterDirection.Output,
                    Size = 10
                };

                using (SqlConnection _connection = new(Database.GetConnectionString()))
                {
                    _connection.Open();
                    using (SqlCommand _command = _connection.CreateCommand())
                    {
                        _command.CommandText = "App.proc_DefaultTaxCode";
                        _command.CommandType = CommandType.StoredProcedure;
                        _command.Parameters.Add(_taxDescription);
                        _command.Parameters.Add(_taxCode);

                        await _command.ExecuteNonQueryAsync();
                    }
                    _connection.Close();
                }

                return _taxCode.Value == DBNull.Value ? string.Empty : (string)_taxCode.Value;
            }
            catch (Exception e)
            {
                await ErrorLog(e);
                return string.Empty;
            }
        }

        public async Task<(decimal Adjustment, string Note)> TaxAdjustmentGet(DateTime startOn, NodeEnum.TaxType taxType)
        {
            try
            {
                var _startOn = new SqlParameter() {
                    ParameterName = "@StartOn",
                    SqlDbType = SqlDbType.DateTime,
                    Direction = ParameterDirection.Input,
                    Value = startOn
                };

                var _taxTypeCode = new SqlParameter() {
                    ParameterName = "@TaxTypeCode",
                    SqlDbType = SqlDbType.SmallInt,
                    Direction = ParameterDirection.Input,
                    Value = (short)taxType
                };

                var _taxAdjustment = new SqlParameter() {
                    ParameterName = "@TaxAdjustment",
                    SqlDbType = SqlDbType.Decimal,
                    Direction = ParameterDirection.Output,
                    Precision = 18,
                    Scale = 5
                };

                var _taxAdjustmentNote = new SqlParameter() {
                    ParameterName = "@TaxAdjustmentNote",
                    SqlDbType = SqlDbType.NVarChar,
                    Direction = ParameterDirection.Output,
                    Size = -1
                };

                using (SqlConnection _connection = new(Database.GetConnectionString()))
                {
                    _connection.Open();
                    using (SqlCommand _command = _connection.CreateCommand())
                    {
                        _command.CommandText = "Cash.proc_TaxAdjustmentGet";
                        _command.CommandType = CommandType.StoredProcedure;
                        _command.Parameters.Add(_startOn);
                        _command.Parameters.Add(_taxTypeCode);
                        _command.Parameters.Add(_taxAdjustment);
                        _command.Parameters.Add(_taxAdjustmentNote);

                        await _command.ExecuteNonQueryAsync();
                    }
                    _connection.Close();
                }

                return (
                    _taxAdjustment.Value == DBNull.Value ? 0m : (decimal)_taxAdjustment.Value,
                    _taxAdjustmentNote.Value == DBNull.Value ? string.Empty : (string)_taxAdjustmentNote.Value);
            }
            catch (Exception e)
            {
                await ErrorLog(e);
                return (0m, string.Empty);
            }
        }

        public async Task<TaxHubProjectedTaxDue> GetProjectedTaxDueAsync(DateTime asOfDate)
        {
            try
            {
                var result = new TaxHubProjectedTaxDue();

                using SqlConnection connection = new(Database.GetConnectionString());
                await connection.OpenAsync();

                using (SqlCommand command = connection.CreateCommand())
                {
                    command.CommandType = CommandType.StoredProcedure;
                    command.CommandText = "Cash.proc_TaxObligations";
                    command.Parameters.Add(new SqlParameter("@AsOfDate", SqlDbType.Date)
                    {
                        Value = asOfDate.Date
                    });

                    using var reader = await command.ExecuteReaderAsync();

                    if (await reader.ReadAsync() && !reader.IsDBNull(0))
                        result = result with { VatDue = reader.GetDecimal(0) };

                    if (await reader.NextResultAsync())
                    {
                        if (await reader.ReadAsync() && !reader.IsDBNull(0))
                            result = result with { BusinessTaxDue = reader.GetDecimal(0) };
                    }
                }

                return result;
            }
            catch (Exception e)
            {
                await ErrorLog(e);
                return new TaxHubProjectedTaxDue();
            }
        }
        #endregion
    }
}
