# Business Intelligence

## 1. Purpose

Introduce live, interactive financial visualisations into Trade Control, completing the Accounts Mode functional offering and establishing a foundation for subsequent MIS Mode analytics.

The project shall exploit the existing relational, recursive and economic structures of Trade Control rather than introduce a secondary business model.

## 2. Objectives

### Objective 1 — Reconnaissance

Investigate suitable open-source embedded visualisation technologies, with Apache ECharts as the initial candidate.

Establish compatibility with the existing ASP.NET Core, Blazor and MudBlazor architecture.

### Objective 2 — Home Dashboard

Introduce five financial visualisations based on the original Trade Control prototype:

- Debtors and creditors.
- Period performance.
- Cash position.
- Closing balances.
- Invoice register (income, expenditure and margin).

The dashboard shall provide an immediately useful financial overview for micro and small businesses.

### Objective 3 — Business Intelligence Module

Introduce a dedicated analytical workspace supporting interconnected visualisations, recursive exploration and polarity switching.

The initial implementation shall concentrate on Subject namespace analysis, exploiting existing DAG relationships to analyse trading activity according to classifications defined by the business.

The analytical components shall remain independent of the business meaning assigned to a namespace.

### Objective 4 — MIS Mode Readiness

Ensure that the implementation can subsequently accommodate visualisations of goods, services, production and demand structures without requiring a replacement analytical architecture.

MIS Mode implementation is outside the scope of this project.

## 3. Architectural Principles

- The operational database remains the authoritative source of business information.
- No offline dataset synchronisation or secondary semantic model.
- Existing database contracts and application services shall be reused wherever appropriate.
- Recursive relationships shall provide the basis for hierarchical analysis and drill-down.
- Cash polarity shall provide a common mechanism for income and expenditure analysis.
- Visualisation components shall support shared selection and filtering.
- Drill-through shall provide access to originating operational records and existing workspaces.
- Data projection and interaction state shall remain independent of the rendering technology.
- Financial aggregations shall reconcile with existing financial reports.
- DAG traversal shall account for overlapping membership and prevent unintended double counting.
- The solution shall remain compatible with low-cost multi-tenant hosting and open-source distribution.

## 4. Initial Reconnaissance

Review the existing repository, database schema, Subject Browser, financial reporting contracts, invoice register and application architecture.

Investigate Apache ECharts, its available Blazor integrations and native MudBlazor charting capabilities.

Establish the feasibility of:

1. Rendering interactive charts within the existing application.
2. Loading and refreshing live data through application services.
3. Propagating selections between independent charts.
4. Performing recursive drill-down through Subject namespaces.
5. Switching between income and expenditure without changing the analytical structure.
6. Drilling through to underlying transaction records.
7. Navigating to existing operational workspaces.
8. Clearing selections and restoring the original analytical context.
9. Supporting existing themes and responsive layouts.
10. Maintaining acceptable database and application resource consumption.

Verify licensing, dependency maturity, event handling, integration complexity and deployment implications.

Where documentation is insufficient, undertake a minimal isolated proof of concept to establish functional reality.

## 5. Reconnaissance Deliverables

Produce a reconnaissance report containing:

- Findings against each feasibility requirement.
- Existing contracts and components suitable for reuse.
- Identified functional or technical gaps.
- Visualisation technology recommendation.
- Proposed integration architecture.
- Performance and deployment considerations.
- Recommended implementation sequence.
- Proposed acceptance criteria for each objective.

Identify any decisions requiring approval before implementation.

Do not commence production implementation or introduce permanent dependencies until the reconnaissance has been reviewed and approved.

## 6. Scope Exclusions

- Independent BI servers.
- Data warehouses and offline analytical datasets.
- DAX or equivalent analytical expression languages.
- General-purpose report or dashboard designers.
- Industry-specific analytical templates.
- Shader-based rendering experiments.
- MIS Mode functionality.

These exclusions establish the initial project boundary and do not preclude subsequent development.
