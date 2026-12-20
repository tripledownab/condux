"use client";

import { useTranslations } from "next-intl";
import { useListProjects } from "@/src/api/generated/condux";
import { Notice } from "@/src/components/notice";
import { canManageOrg, OrgStatus, useCurrentOrg } from "@/src/orgs/current-org";
import { ProjectsTable } from "@/src/projects/projects-table";
import { CreateProjectForm } from "@/src/settings/create-project-form";

// The top-level Projects index: every project in the org as a table row leading to its detail page,
// plus a create form for admins. Per-project management (rename, delete, DSN keys) lives on the detail
// page.
export function ProjectsIndex() {
  const translate = useTranslations("projects");
  const current = useCurrentOrg();

  if (current.status === OrgStatus.Loading) {
    return <Notice>{translate("loading")}</Notice>;
  }
  if (current.status === OrgStatus.Error) {
    return <Notice>{translate("error")}</Notice>;
  }
  if (current.status === OrgStatus.NoOrg) {
    return <Notice>{translate("noOrg")}</Notice>;
  }

  const canManage = canManageOrg(current.role);
  return (
    <div className="flex flex-col gap-8">
      <div>
        <h1 className="font-heading text-2xl font-semibold text-foreground">
          {translate("title")}
        </h1>
        <p className="mt-1 text-sm text-muted-foreground">{translate("description")}</p>
      </div>
      <ProjectList orgId={current.org.id} />
      {canManage ? <CreateProjectForm orgId={current.org.id} /> : null}
    </div>
  );
}

function ProjectList({ orgId }: { orgId: number }) {
  const translate = useTranslations("projects");
  const projects = useListProjects(orgId);

  if (projects.isPending) {
    return <Notice>{translate("loading")}</Notice>;
  }
  if (projects.isError) {
    return <Notice>{translate("error")}</Notice>;
  }
  const list = projects.data?.data ?? [];
  if (list.length === 0) {
    return <Notice>{translate("empty")}</Notice>;
  }
  return <ProjectsTable orgId={orgId} projects={list} />;
}
