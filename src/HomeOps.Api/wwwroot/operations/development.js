function renderLocalGit(data) {
  show("git-dirty", numeric(data?.dirtyRepositories, "", integers));
  show("git-changed", numeric(data?.changedFiles, "", integers));
  show("git-untracked", numeric(data?.untrackedFiles, "", integers));

  const dirty = list(data?.repositories).filter(row => typeof row?.name === "string" && row.changedFiles > 0)
    .sort((left, right) => right.changedFiles - left.changedFiles || left.name.localeCompare(right.name, locale));
  const detail = [];
  let delta = data?.trackedNet;
  let deltaScope = data?.lineStatsComplete === false ? "Delvis radtäckning" : "";
  if (!delta) {
    const sample = dirty.flatMap(repo => list(repo.worktrees)
      .filter(tree => tree?.lineStatsComplete === true && tree.trackedNet?.files > 0)
      .map(tree => ({ project: repo.name, tree })))
      .sort((left, right) => right.tree.trackedNet.files - left.tree.trackedNet.files)[0];
    if (sample) {
      delta = sample.tree.trackedNet;
      deltaScope = sample.project + ", en arbetskatalog";
    }
  }
  if (known(delta?.addedLines) && known(delta?.removedLines)) {
    detail.push("+" + numeric(delta.addedLines, "", integers) + " / −" + numeric(delta.removedLines, " spårade rader", integers));
    if (deltaScope) detail.push(deltaScope);
  }
  if (known(data?.aheadRepositories)) detail.push(numeric(data.aheadRepositories, " repon före känd upstream", integers));
  if (data?.worktreeStatusComplete === false) detail.push("Delvis täckning");
  show("git-workspace-detail", detail.join(" · "));

  const projects = dirty.slice(0, 2).map(row => row.name + " " + numeric(row.changedFiles, "", integers));
  if (dirty.length > projects.length) projects.push("+" + integers.format(dirty.length - projects.length) + " repon");
  show("git-dirty-projects", projects.join(" · "));
  const commits = numeric(data?.todayCommits, "", integers) + " / " + numeric(data?.sevenDayCommits, "", integers);
  show("git-commits", commits + (data?.historyComplete === false ? " · delvis" : ""));
  telemetryTrend("git-trend", list(data?.days).slice(-7), row => row.commits, { minimum: 0 });
}

function renderGitHub(data, source) {
  const showMeasures = source?.status !== "notConfigured" && data != null;
  fields["github-values"].hidden = !showMeasures;
  show("github-commits-day", numeric(data?.todayCommits, "", integers));
  show("github-commits-week", numeric(data?.sevenDayCommits, "", integers));
  show("github-merges", numeric(data?.mergedPullRequestsSevenDays, "", integers));

  const detail = [];
  if (showMeasures) {
    if (known(data.failedWorkflowRunsSevenDays) && data.failedWorkflowRunsSevenDays > 0) {
      detail.push(numeric(data.failedWorkflowRunsSevenDays, " CI-fel på 7 d", integers));
    }
    if (Number.isFinite(timestamp(data.latestReleaseAt))) detail.push("Release " + shortDateTime(data.latestReleaseAt));
    if (data.coverage === false) detail.push("Delvis täckning");
  }
  show("github-detail", detail.join(" · "));
  fields["github-detail"].dataset.status = showMeasures && data.failedWorkflowRunsSevenDays > 0 ? "stale" : "";
}
