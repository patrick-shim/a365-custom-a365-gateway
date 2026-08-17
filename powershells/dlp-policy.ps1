### DLP Policy Creation Script ###

Import-Module ExchangeOnlineManagement
Connect-IPPSSession -UserPrincipalName admin@diax48836189.onmicrosoft.com

# $policyName = "A365 Tourist OBO Python DLP (OBS Gateway)"
# $agentAppId = "29fa5cc5-c42b-4bdc-8f99-d85a5b91ad01"
# $agentAppName = "a365-tourist-obo-python Blueprint"

# bb09cd36-7a3e-4bec-bc36-37a7a8e6785d
# SeoulTourist Blueprint

# DLP 규칙 이름
$policyName = "Seoul Tourist DLP"

# Agent ID가 속해있는 Blueprint ID
$agentAppId = "bb09cd36-7a3e-4bec-bc36-37a7a8e6785d"

# Agent (Blueprint) 이름
$agentAppName = "SeoulTourist Blueprint"

# DLP 정책 적용 위치
$locations = "[{`"Workload`":`"Applications`",`"Location`":`"$agentAppId`",`"LocationDisplayName`":`"$agentAppName`",`"LocationSource`":`"Entra`",`"LocationType`":`"Individual`",`"Inclusions`":[{`"Type`":`"Tenant`",`"Identity`":`"All`"}]}]"

# DLP 정책 생성
New-DlpCompliancePolicy `
  -Name $policyName `
  -Mode Enable `
  -Locations $locations `
  -EnforcementPlanes @("Application")

# SIT (민감 정보 유형) 목록 - Purview에서 정의해둔 SIT (ID 대신 이름을 바로 적용할 수도 있음). 여러개가 있을 경우 아래와 같이 
# 배열로 정의해서 전달 가능

$sensitiveInfoTypes = @(
    @{Name="50842eb7-edc8-4019-85dd-5a5c1f2bb085"; MinCount="1"},
    @{Name="3da0b024-4c08-406b-9f9e-de96accd0209"; MinCount="1"},
    @{Name="5b802e18-ba80-44c4-bc83-bf2ad36ae36a"; MinCount="1"},
    @{Name="cb725748-0f69-4282-8a03-e9b222a10a18"; MinCount="1"},
    @{Name="98933bce-7ea9-44c1-94cc-ef2e90765245"; MinCount="1"},
    @{Name="8eb3e8ef-d950-4483-9d17-d963611dbd3b"; MinCount="1"},
    @{Name="26265acf-f143-4fd2-b632-9c186b681348"; MinCount="1"}
)

# DLP 규칙 생성 적용 (민감 정보 유형)
New-DlpComplianceRule `
  -Name $policyName `
  -Policy $policyName `
  -ContentContainsSensitiveInformation $sensitiveInfoTypes `
  -RestrictAccess @(@{setting="UploadText"; value="Block"})