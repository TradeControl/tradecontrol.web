using System.Data;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using TradeControl.Web.Tenancy;

internal static class SqlApplicantInvitationStoreTests
{
    public static async Task<int> RunAsync(string[] args)
    {
        const string databaseArgument = "--commercial-invitation-db=";
        const string instanceArgument = "--commercial-invitation-instance=";
        var database = args.SingleOrDefault(arg => arg.StartsWith(databaseArgument, StringComparison.Ordinal));
        if (database is null)
            return 0;

        var name = database[databaseArgument.Length..];
        var instance = args.Single(arg => arg.StartsWith(instanceArgument, StringComparison.Ordinal))[instanceArgument.Length..];
        var connectionString = LocalConnection(name, instance);
        var instanceId = Guid.Parse(instance);
        var runtime = new SqlApplicantInvitationStore(connectionString, "local", instance);
        var applicant = Guid.NewGuid();
        var firstInvitation = Guid.NewGuid();
        var replacement = Guid.NewGuid();
        var operatorId = Guid.NewGuid();
        var contact = Guid.NewGuid();
        var delivered = Guid.NewGuid();

        await using var operatorConnection = new SqlConnection(connectionString);
        await operatorConnection.OpenAsync();
        await ExecuteAsync(operatorConnection, "Commercial.CheckRuntimeIdentity",
            new SqlParameter("@EnvironmentName", SqlDbType.VarChar, 32) { Value = "local" },
            Reference("@DatabaseInstanceId", instanceId));

        await ExecuteTextAsync(operatorConnection, """
            IF DATABASE_PRINCIPAL_ID('tc_invitation_proof_operator') IS NULL
            BEGIN
                CREATE USER tc_invitation_proof_operator WITHOUT LOGIN;
                ALTER ROLE tradecontrol_commercial_invitation_operator ADD MEMBER tc_invitation_proof_operator;
            END;
            """);
        await ExecuteTextAsync(operatorConnection, """
            INSERT Commercial.SignupJurisdiction (JurisdictionCode, JurisdictionName, IsEnabled)
            VALUES (N'IE', N'Ireland', 1), (N'NO', N'Norway', 0);
            """);

        var assertions = 0;
        void Assert(bool passed, string message)
        {
            assertions++;
            if (!passed)
                throw new InvalidOperationException(message);
        }

        Task IssueAsync(Guid id, Guid? previous = null) =>
            ExecuteOperatorAsync(operatorConnection, "Commercial.IssueInvitation",
                Reference("@InvitationId", id), Reference("@ApplicantId", applicant),
                Reference("@ContactEvidenceReference", contact), Reference("@IssuedBy", operatorId),
                new SqlParameter("@LifetimeMinutes", SqlDbType.Int) { Value = 5 },
                new SqlParameter("@SupersedesInvitationId", SqlDbType.UniqueIdentifier)
                {
                    Value = previous is { } prior ? prior : DBNull.Value
                },
                new SqlParameter("@ReissueReason", SqlDbType.NVarChar, 160)
                {
                    Value = previous is not null ? "Synthetic lost response" : DBNull.Value
                });

        Task DeliverAsync(Guid id, Guid evidence) =>
            ExecuteOperatorAsync(operatorConnection, "Commercial.RecordInvitationDelivery",
                Reference("@InvitationId", id), Reference("@DeliveryEvidenceReference", evidence),
                Reference("@RecordedBy", operatorId));

        await IssueAsync(firstInvitation);
        await IssueAsync(firstInvitation);
        Assert(await runtime.RedeemAsync(firstInvitation, default) is null,
            "An invitation was usable before delivery evidence was recorded.");
        await DeliverAsync(firstInvitation, delivered);
        var availableJurisdictions = await runtime.ReadSignupJurisdictionsAsync(default);
        Assert(availableJurisdictions.Any(option => option.Code == "IE")
            && availableJurisdictions.All(option => option.Code != "NO"),
            "Signup did not read the enabled jurisdictions from the commercial database.");
        Assert(await runtime.RedeemAsync(firstInvitation, default, new("NO", ApplicantSignupSelection.Company, "BS27 3AA")) is null,
            "A disabled jurisdiction was accepted during redemption.");
        await DeliverAsync(firstInvitation, delivered);
        await ExpectSqlErrorAsync(() => DeliverAsync(firstInvitation, Guid.NewGuid()), 51409);
        assertions++;

        var selection = new ApplicantSignupSelection("UK", ApplicantSignupSelection.Company, "BS27 3AA");
        var claims = await Task.WhenAll(runtime.RedeemAsync(firstInvitation, default, selection),
            runtime.RedeemAsync(firstInvitation, default, selection));
        var operatorStore = new SqlInvitationOperatorStore(new CommercialInvitationDatabase(connectionString, "local", instance));
        using var declaration = operatorConnection.CreateCommand();
        declaration.CommandText = "SELECT CONCAT(JurisdictionCode, ':', BusinessType, ':', Postcode) FROM Commercial.Applicant WHERE ApplicantId = @applicant";
        declaration.Parameters.Add(Reference("@applicant", applicant));
        Assert(await declaration.ExecuteScalarAsync() is "UK:Company:BS27 3AA",
            "The registered company declaration and postcode were not recorded at redemption.");
        Assert(claims.Count(id => id == applicant) == 1 && claims.Count(id => id is null) == 1,
            "Concurrent SQL redemption did not produce exactly one applicant grant.");

        var reconnected = new SqlApplicantInvitationStore(connectionString, "local", instance);
        Assert(await reconnected.RedeemAsync(firstInvitation, default) is null
            && await reconnected.IsSessionActiveAsync(applicant, firstInvitation, default)
            && !await reconnected.IsSessionActiveAsync(Guid.NewGuid(), firstInvitation, default),
            "Persisted redemption or applicant binding did not survive reconnection.");
        await ExpectSqlErrorAsync(() => new SqlApplicantInvitationStore(connectionString, "local", Guid.NewGuid().ToString())
            .RedeemAsync(firstInvitation, default), 51404);
        assertions++;

        await IssueAsync(replacement, firstInvitation);
        await IssueAsync(replacement, firstInvitation);
        Assert(!await reconnected.IsSessionActiveAsync(applicant, firstInvitation, default)
            && await reconnected.RedeemAsync(firstInvitation, default) is null,
            "Reissue did not retire the previous session and invitation.");
        await DeliverAsync(replacement, Guid.NewGuid());
        Assert(await reconnected.RedeemAsync(replacement, default) == applicant
            && await reconnected.IsSessionActiveAsync(applicant, replacement, default),
            "The replacement invitation failed to establish a grant for the same applicant.");

        await ExecuteOperatorAsync(operatorConnection, "Commercial.RevokeApplicant",
            Reference("@ApplicantId", applicant), Reference("@RevokedBy", operatorId));
        Assert(!await reconnected.IsSessionActiveAsync(applicant, replacement, default),
            "A revoked applicant retained an active grant.");

        using var permissions = operatorConnection.CreateCommand();
        permissions.CommandText = """
            IF DATABASE_PRINCIPAL_ID('tc_invitation_proof_runtime') IS NULL
            BEGIN
                CREATE USER tc_invitation_proof_runtime WITHOUT LOGIN;
                ALTER ROLE tradecontrol_commercial_invitation_runtime ADD MEMBER tc_invitation_proof_runtime;
            END;
            EXECUTE AS USER = 'tc_invitation_proof_runtime';
            SELECT CONVERT(bit, CASE
                WHEN HAS_PERMS_BY_NAME('Commercial.RedeemInvitation', 'OBJECT', 'EXECUTE') = 1
                 AND HAS_PERMS_BY_NAME('Commercial.IsApplicantSessionActive', 'OBJECT', 'EXECUTE') = 1
                 AND HAS_PERMS_BY_NAME('Commercial.GetApplicantOnboarding', 'OBJECT', 'EXECUTE') = 1
                 AND HAS_PERMS_BY_NAME('Commercial.ConfirmApplicantEmailVerification', 'OBJECT', 'EXECUTE') = 1
                 AND HAS_PERMS_BY_NAME('Commercial.ListInvitations', 'OBJECT', 'EXECUTE') = 0
                 AND HAS_PERMS_BY_NAME('Commercial.ArchiveInvitation', 'OBJECT', 'EXECUTE') = 0
                 AND ISNULL(HAS_PERMS_BY_NAME('Commercial.IssueApplicantEmailVerification', 'OBJECT', 'EXECUTE'), 0) = 0
                 AND ISNULL(HAS_PERMS_BY_NAME('Commercial.ApplicantEmailVerification', 'OBJECT', 'SELECT'), 0) = 0
                 AND ISNULL(HAS_PERMS_BY_NAME('Commercial.IssueInvitation', 'OBJECT', 'EXECUTE'), 0) = 0
                 AND ISNULL(HAS_PERMS_BY_NAME('Commercial.RecordInvitationDelivery', 'OBJECT', 'EXECUTE'), 0) = 0
                 AND ISNULL(HAS_PERMS_BY_NAME('Commercial.AdvanceApplicantOnboarding', 'OBJECT', 'EXECUTE'), 0) = 0
                 AND ISNULL(HAS_PERMS_BY_NAME('Commercial.BindApprovedApplicant', 'OBJECT', 'EXECUTE'), 0) = 0
                 AND ISNULL(HAS_PERMS_BY_NAME('Commercial.RecordCommissioningProgress', 'OBJECT', 'EXECUTE'), 0) = 0
                 AND ISNULL(HAS_PERMS_BY_NAME('Commercial.ApplicantCommissioningProgress', 'OBJECT', 'SELECT'), 0) = 0
                 AND ISNULL(HAS_PERMS_BY_NAME('Commercial.ApplicantInvitation', 'OBJECT', 'SELECT'), 0) = 0
                THEN 1 ELSE 0 END);
            REVERT;
            """;
        Assert(await permissions.ExecuteScalarAsync() is true, "The SQL runtime role exceeds its invitation permissions.");

        await ExpectSqlErrorAsync(() => ExecuteOperatorAsync(operatorConnection, "Commercial.RedeemInvitation",
            new SqlParameter("@EnvironmentName", SqlDbType.VarChar, 32) { Value = "local" },
            Reference("@DatabaseInstanceId", instanceId), Reference("@InvitationId", firstInvitation)), 229);
        assertions++;

        applicant = Guid.NewGuid();
        var handoff = Guid.NewGuid();
        await IssueAsync(handoff);
        await DeliverAsync(handoff, Guid.NewGuid());
        await ApplicantRestartProof.RunAsync(name, instance, handoff);
        assertions++;

        applicant = Guid.NewGuid();
        var verifyInvitation = Guid.NewGuid();
        const string invitationRecipient = "trader@example.test";
        var issued = await operatorStore.IssueAsync(new(verifyInvitation, applicant, contact, 5, null, null, invitationRecipient), operatorId, default);
        async Task<HostingInvitationSummary> VerificationRowAsync() =>
            (await operatorStore.ListInvitationsAsync(0, archived: false, default)).Single(row => row.InvitationId == verifyInvitation);
        Assert(await VerificationRowAsync() is { Status: "Pending delivery", RecipientEmail: invitationRecipient, CanArchive: true } pending
            && pending.ExpiresAtUtc == issued.ExpiresAtUtc && pending.RedeemedAtUtc is null,
            "The operator list did not show the recipient and pending delivery status.");
        await DeliverAsync(verifyInvitation, Guid.NewGuid());
        Assert((await VerificationRowAsync()).Status == "Invited", "The operator list did not reflect recorded delivery.");
        Assert(await runtime.RedeemAsync(verifyInvitation, default, requireBusinessDetails: true) == applicant,
            "Could not establish the verification applicant session.");
        var emailVerification = new SqlApplicantEmailVerificationStore(new CommercialInvitationDatabase(connectionString, "local", instance));
        var firstDigest = ApplicantEmailVerification.Digest(new string('a', 43));
        var secondDigest = ApplicantEmailVerification.Digest(new string('b', 43));
        Assert(await emailVerification.IssueAsync(applicant, operatorId, firstDigest, default) is null,
            "Email verification was issued before the applicant supplied an address.");
        var details = new SignupBusinessDetails("Synthetic business", "10 Test Road", "Named contact", "01234567890", "contact@example.test")
            { MainEmailAddress = "office@example.test" };
        var termsVersion = PlatformHostPipelineTests.TestTerms.VersionReference;
        Assert(!await runtime.SubmitBusinessDetailsAsync(applicant, verifyInvitation, selection, details, Guid.Empty, default),
            "The commercial database accepted a new application without a terms version.");
        Assert(await runtime.SubmitBusinessDetailsAsync(applicant, verifyInvitation, selection, details, termsVersion, default),
            "Verification test could not save the named applicant.");
        Assert(await runtime.SubmitBusinessDetailsAsync(applicant, verifyInvitation, selection, details, termsVersion, default)
            && !await runtime.SubmitBusinessDetailsAsync(applicant, verifyInvitation, selection, details, Guid.NewGuid(), default),
            "A retry did not preserve the terms accepted with the original application.");
        using var acceptance = operatorConnection.CreateCommand();
        acceptance.Parameters.Add(Reference("@applicant", applicant));
        acceptance.Parameters.Add(Reference("@terms", termsVersion));
        acceptance.CommandText = "SELECT COUNT(*) FROM Commercial.ApplicantBusinessDetails "
            + "WHERE ApplicantId=@applicant AND TermsVersionReference=@terms AND TermsAcceptedAtUtc IS NOT NULL;";
        Assert(await acceptance.ExecuteScalarAsync() is 1, "The submitted application did not retain the terms version and acceptance time.");
        var awaiting = await VerificationRowAsync();
        Assert(awaiting.Status == "Awaiting verification" && awaiting.ContactEmail == details.EmailAddress,
            "The operator list did not distinguish the invitation recipient from the unverified contact.");
        var delivery = await emailVerification.IssueAsync(applicant, operatorId, firstDigest, default);
        Assert(delivery?.EmailAddress == details.EmailAddress && delivery.ContactName == details.ContactName
            && (await runtime.ReadAsync(applicant, verifyInvitation, default))?.Stage == nameof(ApplicantOnboardingStage.Applied),
            "Issuing verification advanced the application or selected the general business address.");
        Assert(await emailVerification.IssueAsync(applicant, operatorId, secondDigest, default) is null
            && await emailVerification.ConfirmAsync(secondDigest, default) is null, "A rapid resend or an unknown token was accepted.");

        using var editVerification = operatorConnection.CreateCommand();
        editVerification.Parameters.Add(Reference("@applicant", applicant));
        editVerification.CommandText = """
            UPDATE Commercial.ApplicantEmailVerification SET IssuedAtUtc = DATEADD(hour,-2,SYSUTCDATETIME()),
                ExpiresAtUtc = DATEADD(hour,-1,SYSUTCDATETIME()) WHERE ApplicantId = @applicant;
            """;
        await editVerification.ExecuteNonQueryAsync();
        Assert(await emailVerification.ConfirmAsync(firstDigest, default) is null
            && await emailVerification.IssueAsync(applicant, operatorId, secondDigest, default) is not null,
            "An expired link was accepted or prevented issuing a replacement.");

        editVerification.CommandText = """
            UPDATE Commercial.ApplicantEmailVerification SET ExpiresAtUtc = DATEADD(minute,30,SYSUTCDATETIME())
            WHERE ApplicantId = @applicant AND SupersededAtUtc IS NOT NULL;
            UPDATE Commercial.ApplicantBusinessDetails SET EmailAddress = N'changed@example.test' WHERE ApplicantId = @applicant;
            """;
        await editVerification.ExecuteNonQueryAsync();
        Assert(await emailVerification.ConfirmAsync(firstDigest, default) is null
            && await emailVerification.ConfirmAsync(secondDigest, default) is null,
            "A superseded link or one issued for a different email address was accepted.");
        editVerification.CommandText = "UPDATE Commercial.ApplicantBusinessDetails SET EmailAddress = N'contact@example.test' WHERE ApplicantId = @applicant;";
        await editVerification.ExecuteNonQueryAsync();
        var confirms = await Task.WhenAll(emailVerification.ConfirmAsync(secondDigest, default),
            emailVerification.ConfirmAsync(secondDigest, default));
        Assert(confirms.All(result => result == (applicant, verifyInvitation))
            && (await runtime.ReadAsync(applicant, verifyInvitation, default))?.Stage == nameof(ApplicantOnboardingStage.EmailVerified)
            && await emailVerification.IssueAsync(applicant, operatorId, firstDigest, default) is null,
            "Concurrent confirmation did not produce one durable verification stage or allowed another email afterward.");
        Assert((await VerificationRowAsync()).Status == "Verified", "The operator list did not reflect email confirmation.");
        editVerification.CommandText = """
            SELECT COUNT(*) FROM Commercial.ApplicantOnboardingTransition t
            JOIN Commercial.ApplicantEmailVerification v ON v.VerificationId = t.EvidenceReference
            WHERE t.ApplicantId = @applicant AND t.RecordedBy = @applicant AND t.Stage = 10 AND v.ConfirmedAtUtc IS NOT NULL;
            """;
        Assert(await editVerification.ExecuteScalarAsync() is 1, "Verification was not recorded once with the applicant and evidence reference.");

        await operatorStore.ArchiveInvitationAsync(verifyInvitation, operatorId, default);
        await operatorStore.ArchiveInvitationAsync(verifyInvitation, Guid.NewGuid(), default);
        var archived = (await operatorStore.ListInvitationsAsync(0, archived: true, default)).Single(row => row.InvitationId == verifyInvitation);
        Assert(archived is { Status: "Archived", CanArchive: false, ContactEmail: "contact@example.test", RedeemedAtUtc: not null }
            && !(await operatorStore.ListInvitationsAsync(0, archived: false, default)).Any(row => row.InvitationId == verifyInvitation)
            && !await runtime.IsSessionActiveAsync(applicant, verifyInvitation, default)
            && await emailVerification.ConfirmAsync(secondDigest, default) is null,
            "Archiving did not retain history, remove the invitation from the active queue, or close applicant access.");
        editVerification.CommandText = "SELECT ArchivedBy FROM Commercial.ApplicantInvitation WHERE ApplicantId = @applicant;";
        Assert(await editVerification.ExecuteScalarAsync() is Guid archivedBy && archivedBy == operatorId,
            "Repeating the archive action replaced the original operator evidence.");

        await ExecuteTextAsync(operatorConnection, "UPDATE Commercial.SignupJurisdiction SET IsEnabled = 0 WHERE JurisdictionCode = N'IE';");
        var workflow = await PlatformHostPipelineTests.VerifyOperatorWorkflowAsync(runtime, operatorStore);
        using var audit = operatorConnection.CreateCommand();
        audit.CommandText = """
            SELECT i.IssuedBy, i.DeliveryRecordedBy, a.RevokedBy,
                (SELECT COUNT(*) FROM Commercial.ApplicantOnboardingTransition AS t
                 WHERE t.ApplicantId = a.ApplicantId AND t.RecordedBy = @operator),
                (SELECT COUNT(*) FROM Commercial.ApplicantProviderBinding AS b WHERE b.RecordedBy = @operator),
                (SELECT COUNT(*) FROM Commercial.ProviderCustomerBinding AS c WHERE c.ProviderTenantId = binding.ProviderTenantId),
                (SELECT COUNT(*) FROM Commercial.ProviderAgreementBinding AS p WHERE p.ProviderTenantId = binding.ProviderTenantId),
                details.BusinessName, details.BusinessAddress, details.CompanyNumber, details.ContactName,
                details.JobTitle, details.EmailAddress, details.WebSite,
                (SELECT COUNT(*) FROM Commercial.ApplicantOnboardingTransition AS t WHERE t.ApplicantId = a.ApplicantId
                    AND t.Stage = 30 AND t.RecordedBy = a.ApplicantId AND t.EvidenceReference = a.ApplicantId
                    AND t.TermsVersionReference = details.TermsVersionReference AND t.RecordedAtUtc = details.TermsAcceptedAtUtc)
            FROM Commercial.ApplicantInvitation AS i
            JOIN Commercial.Applicant AS a ON a.ApplicantId = i.ApplicantId
            JOIN Commercial.ApplicantProviderBinding AS binding ON binding.ApplicantId = a.ApplicantId
            JOIN Commercial.ApplicantBusinessDetails AS details ON details.ApplicantId = a.ApplicantId
            WHERE i.InvitationId = @invitation AND a.ApplicantId = @applicant;
            """;
        audit.Parameters.Add(Reference("@invitation", workflow.Invitation));
        audit.Parameters.Add(Reference("@applicant", workflow.Applicant));
        audit.Parameters.Add(Reference("@operator", workflow.Operator));
        await using var evidence = await audit.ExecuteReaderAsync(CommandBehavior.SingleRow);
        Assert(await evidence.ReadAsync() && evidence.GetGuid(0) == workflow.Operator
            && evidence.GetGuid(1) == workflow.Operator && evidence.GetGuid(2) == workflow.Operator
            && evidence.GetInt32(3) == 3 && evidence.GetInt32(14) == 1,
            "The operator workflow did not retain the authenticated operator on the durable records.");
        Assert(evidence.GetInt32(4) == 2 && evidence.GetInt32(5) == 1 && evidence.GetInt32(6) == 1,
            "The provider handoff duplicated the customer or agreement, or lost applicant binding evidence.");
        Assert(evidence.GetString(7) == "Pilot Business" && evidence.GetString(8) == "10 Test Road\nCheddar"
            && evidence.GetString(9) == "12345678" && evidence.GetString(10) == "Sam Example"
            && evidence.GetString(11) == "Director" && evidence.GetString(12) == "sam@example.test"
            && evidence.GetString(13) == "https://example.test",
            "The submitted business and named contact details were not retained.");

        Console.WriteLine($"Commercial SQL invitation tests passed ({assertions} assertions).");
        return assertions;
    }

    public static string LocalConnection(string name, string instance)
    {
        if (!Regex.IsMatch(name, @"\Atc_live_invite_test_[a-f0-9]{8}\z")
            || !Guid.TryParse(instance, out var id) || id == Guid.Empty)
            throw new InvalidOperationException("Use a disposable localhost invitation database with an explicit identity.");

        return new SqlConnectionStringBuilder
        {
            DataSource = "localhost",
            InitialCatalog = name,
            IntegratedSecurity = true,
            TrustServerCertificate = true,
            Pooling = false
        }.ConnectionString;
    }

    private static SqlParameter Reference(string name, Guid value) =>
        new(name, SqlDbType.UniqueIdentifier) { Value = value };

    private static async Task ExecuteAsync(SqlConnection connection, string procedure, params SqlParameter[] parameters)
    {
        using var command = new SqlCommand(procedure, connection) { CommandType = CommandType.StoredProcedure };
        command.Parameters.AddRange(parameters);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task ExecuteOperatorAsync(SqlConnection connection, string procedure,
        params SqlParameter[] parameters)
    {
        await ExecuteTextAsync(connection, "EXECUTE AS USER = 'tc_invitation_proof_operator';");
        try
        {
            await ExecuteAsync(connection, procedure, parameters);
        }
        finally
        {
            await ExecuteTextAsync(connection, "REVERT;");
        }
    }

    private static async Task ExecuteTextAsync(SqlConnection connection, string sql)
    {
        using var command = new SqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task ExpectSqlErrorAsync(Func<Task> operation, int number)
    {
        try
        {
            await operation();
        }
        catch (SqlException ex) when (ex.Number == number)
        {
            return;
        }
        throw new InvalidOperationException($"Expected SQL error {number}.");
    }
}
