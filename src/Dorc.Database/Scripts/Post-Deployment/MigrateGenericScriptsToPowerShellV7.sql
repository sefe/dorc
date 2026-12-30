/*
Post-Deployment: Ensure all generic scripts (00 Generic\...) use PowerShell 'v7'.
*/
DECLARE @migratedScriptCount INT = 0;

UPDATE s
SET s.[PowerShellVersionNumber] = N'v7'
FROM [deploy].[Script] s
CROSS APPLY (
    VALUES (
        CASE
            WHEN ISJSON(s.[Path]) = 1 THEN JSON_VALUE(s.[Path], N'$.ScriptPath')
            ELSE s.[Path]
        END
    )
) AS resolved([ScriptPath])
WHERE (s.[PowerShellVersionNumber] IS NULL OR s.[PowerShellVersionNumber] != N'v7')
  AND (
      resolved.[ScriptPath] LIKE N'00 Generic\%'
      OR resolved.[ScriptPath] LIKE N'00 Generic/%'
      OR resolved.[ScriptPath] LIKE N'%\00 Generic\%'
      OR resolved.[ScriptPath] LIKE N'%/00 Generic/%'
  );

SET @migratedScriptCount = @@ROWCOUNT;

PRINT 'Generic scripts PowerShell v7 migration: ' + CAST(@migratedScriptCount AS VARCHAR(10)) + ' script(s) updated to v7.';
GO
