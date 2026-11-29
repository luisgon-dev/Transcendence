\set ON_ERROR_STOP on
INSERT INTO "ChampionVersions" ("ChampionId","PatchVersion","Alias","Name","BalanceHash","Roles") VALUES
  (103,'99.1','Ahri','Ahri','draft-fixture',ARRAY['mage','assassin']),
  (238,'99.1','Zed','Zed','draft-fixture',ARRAY['assassin']),
  (99,'99.1','Lux','Lux','draft-fixture',ARRAY['mage','support']),
  (89,'99.1','Leona','Leona','draft-fixture',ARRAY['tank','support']),
  (86,'99.1','Garen','Garen','draft-fixture',ARRAY['fighter','tank']),
  (64,'99.1','LeeSin','Lee Sin','draft-fixture',ARRAY['fighter']),
  (1,'99.1','Annie','Annie','draft-fixture',ARRAY['mage']),
  (34,'99.1','Anivia','Anivia','draft-fixture',ARRAY['mage']),
  (22,'99.1','Ashe','Ashe','draft-fixture',ARRAY['marksman'])
ON CONFLICT ("ChampionId","PatchVersion") DO NOTHING;

INSERT INTO "DraftChampionRoleStats"
  ("SchemaVersion","Patch","Region","RankTier","ChampionId","Role","Games","Wins","PhysicalDamage","MagicDamage","TrueDamage","DamageGames")
VALUES
  (1,'99.1','NA1','EMERALD',103,'MIDDLE',500,270,500000,10000000,1000000,500),
  (1,'99.1','NA1','EMERALD',238,'MIDDLE',500,250,12000000,300000,500000,500),
  (1,'99.1','NA1','EMERALD',99,'MIDDLE',500,240,500000,8500000,100000,500),
  (1,'99.1','NA1','EMERALD',99,'UTILITY',200,100,100000,1800000,20000,200),
  (1,'99.1','NA1','EMERALD',89,'UTILITY',500,260,1100000,2500000,100000,500),
  (1,'99.1','NA1','EMERALD',86,'TOP',500,250,9000000,500000,1500000,500),
  (1,'99.1','NA1','EMERALD',64,'JUNGLE',500,250,10000000,600000,100000,500),
  (1,'99.1','NA1','EMERALD',1,'MIDDLE',400,200,100000,8000000,100000,400),
  (1,'99.1','NA1','EMERALD',34,'MIDDLE',400,200,200000,9000000,100000,400),
  (1,'99.1','NA1','EMERALD',22,'BOTTOM',500,250,12000000,300000,100000,500)
ON CONFLICT DO NOTHING;

INSERT INTO "DraftPairStats"
  ("SchemaVersion","Patch","RankTier","ChampionId","Role","PartnerChampionId","PartnerRole","PairType","Games","Wins")
VALUES
  (1,'99.1','EMERALD',103,'MIDDLE',238,'MIDDLE','LANE',180,135),
  (1,'99.1','EMERALD',99,'MIDDLE',238,'MIDDLE','LANE',150,45),
  (1,'99.1','EMERALD',1,'MIDDLE',238,'MIDDLE','LANE',100,50),
  (1,'99.1','EMERALD',34,'MIDDLE',238,'MIDDLE','LANE',100,48),
  (1,'99.1','EMERALD',103,'MIDDLE',89,'UTILITY','ALLY',150,110),
  (1,'99.1','EMERALD',89,'UTILITY',103,'MIDDLE','ALLY',150,110),
  (1,'99.1','EMERALD',99,'MIDDLE',89,'UTILITY','ALLY',140,70)
ON CONFLICT DO NOTHING;
INSERT INTO "BuildLabCoverage" ("Patch","Region","Matches","LastCountedAtUtc")
VALUES ('99.1','ALL',1000,now()), ('99.1','NA1',1000,now()) ON CONFLICT DO NOTHING;
INSERT INTO "BuildLabOptionStats"
  ("ChampionId","Role","OpponentChampionId","Region","PrefixHash","Family","Stage","Patch","ActionKey","GoldBucket","Games","Wins","TimingSecondsSum")
VALUES
  (103,'MIDDLE',0,'ALL',-2039914840885289964,1,1,'99.1','6655',2,400,240,280000),
  (103,'MIDDLE',0,'ALL',-2039914840885289964,1,1,'99.1','3157',2,200,100,160000),
  (103,'MIDDLE',238,'ALL',-2039914840885289964,1,1,'99.1','6655',2,130,80,91000),
  (103,'MIDDLE',238,'ALL',-2039914840885289964,1,1,'99.1','3157',2,90,48,72000),
  (103,'MIDDLE',0,'ALL',-8637877184117282966,1,2,'99.1','3157',2,200,120,240000),
  (103,'MIDDLE',0,'ALL',-8637877184117282966,1,2,'99.1','3118',2,150,75,180000)
ON CONFLICT DO NOTHING;
INSERT INTO "ItemVersions" ("ItemId","PatchVersion","Name","Description","Tags","BuildsFrom","BuildsInto","InStore","PriceTotal")
VALUES
  (6655,'99.1','Luden''s Companion','Synthetic test item',ARRAY['SpellDamage'],'{}','{}',true,2850),
  (3157,'99.1','Zhonya''s Hourglass','Synthetic test item',ARRAY['Armor'],'{}','{}',true,3250),
  (3118,'99.1','Malignance','Synthetic test item',ARRAY['SpellDamage'],'{}','{}',true,2700)
ON CONFLICT DO NOTHING;
